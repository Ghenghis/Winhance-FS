using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.WPF.Features.Common.ViewModels;

namespace Winhance.WPF.Features.Common.Services;

/// <summary>
/// Plan G15: the notification-area icon of the tray companion, through Shell_NotifyIcon (WPF has no tray icon and
/// Winhance does not use Windows Forms). The icon is a memory bar drawn here, redrawn when the share in use changes;
/// the menu is the native one. It owns one hidden window (never shown) that receives the icon's clicks. It opens no
/// window and shows no balloon by itself: only a click on the icon or its menu does something.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int CallbackMessage = 0x8000 + 0x51; // WM_APP + 0x51
    private const uint IconId = 1;

    private readonly TrayCompanionViewModel _model;
    private readonly ILogService? _log;
    private readonly HwndSource _window;
    private readonly DispatcherTimer _timer;
    private readonly int _taskbarCreated;
    private IntPtr _icon;
    private int _drawnPercent = -1;
    private bool _drawnPaused;
    private bool _shown;
    private bool _disposed;

    public TrayIcon(TrayCompanionViewModel model, ILogService? log = null)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _log = log;
        var parameters = new HwndSourceParameters("Winhance tray")
        {
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, never made visible
            ExtendedWindowStyle = 0x00000080,         // WS_EX_TOOLWINDOW: not in Alt+Tab or the taskbar
            Width = 0,
            Height = 0,
        };
        _window = new HwndSource(parameters);
        _window.AddHook(WndProc);
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _model.Changed += (_, _) => _window.Dispatcher.BeginInvoke(Update);
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) => Tick(), _window.Dispatcher);
        _timer.Start();
        Update();
    }

    /// <summary>Shows, hides or redraws the icon to match the setting, the memory and the pause.</summary>
    public void Update()
    {
        if (_disposed)
        {
            return;
        }

        if (!_model.IsVisible)
        {
            Remove();
            return;
        }

        var percent = _model.MemoryPercent;
        var paused = _model.IsPaused;
        if (percent != _drawnPercent || paused != _drawnPaused || _icon == IntPtr.Zero)
        {
            var old = _icon;
            _icon = TrayIconPainter.CreateIcon(percent, paused);
            _drawnPercent = percent;
            _drawnPaused = paused;
            Send(_shown ? NimModify : NimAdd);
            _shown = true;
            if (old != IntPtr.Zero)
            {
                DestroyIcon(old);
            }

            return;
        }

        Send(_shown ? NimModify : NimAdd);
        _shown = true;
    }

    private void Tick()
    {
        if (_model.Refresh() || !_shown)
        {
            Update();
        }
        else if (_model.IsVisible)
        {
            Send(NimModify); // the tooltip's "last action" and pause lines
        }
    }

    private void Send(uint message)
    {
        var data = Data();
        if (!ShellNotifyIcon(message, ref data))
        {
            if (message == NimModify)
            {
                // Explorer restarted without telling us: add it again.
                ShellNotifyIcon(NimAdd, ref data);
            }
            else if (message == NimAdd)
            {
                _log?.Log(LogLevel.Warning, "Tray icon: Windows did not add the icon to the notification area.");
                _shown = false;
                return;
            }
        }

        if (message == NimAdd)
        {
            data.TimeoutOrVersion = 4; // NOTIFYICON_VERSION_4
            ShellNotifyIcon(NimSetVersion, ref data);
        }
    }

    private void Remove()
    {
        if (!_shown)
        {
            return;
        }

        var data = Data();
        ShellNotifyIcon(NimDelete, ref data);
        _shown = false;
    }

    private NotifyIconData Data() => new()
    {
        Size = Marshal.SizeOf<NotifyIconData>(),
        Window = _window.Handle,
        Id = IconId,
        Flags = NifMessage | NifIcon | NifTip | NifShowTip,
        CallbackMessage = CallbackMessage,
        Icon = _icon,
        Tip = _model.Tooltip,
        Info = string.Empty,
        InfoTitle = string.Empty,
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _taskbarCreated && _taskbarCreated != 0)
        {
            _shown = false;
            Update();
            return IntPtr.Zero;
        }

        if (msg != CallbackMessage)
        {
            return IntPtr.Zero;
        }

        handled = true;
        var evt = (int)(lParam.ToInt64() & 0xFFFF);
        switch (evt)
        {
            case WmContextMenu:
            case NinSelect:
            case NinKeySelect:
                // A left or right click (or Enter on the icon) opens the menu; "Open Winhance" is its first choice.
                ShowMenu((short)(wParam.ToInt64() & 0xFFFF), (short)((wParam.ToInt64() >> 16) & 0xFFFF));
                break;
        }

        return IntPtr.Zero;
    }

    private void ShowMenu(int x, int y)
    {
        _model.Refresh();
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            foreach (var item in _model.Menu)
            {
                if (item.IsSeparator)
                {
                    AppendMenu(menu, MfSeparator, UIntPtr.Zero, null);
                    continue;
                }

                AppendMenu(menu, MfString | (item.Enabled ? 0u : MfGrayed), (UIntPtr)item.Id, item.Text.Replace("&", "&&", StringComparison.Ordinal));
                if (item.IsDefault)
                {
                    SetMenuDefaultItem(menu, (uint)item.Id, 0);
                }
            }

            // Without this the menu stays open when the user clicks elsewhere (a known notification-area rule).
            SetForegroundWindow(_window.Handle);
            var chosen = TrackPopupMenuEx(menu, TpmReturnCommand | TpmRightButton | TpmNoNotify, x, y, _window.Handle, IntPtr.Zero);
            PostMessage(_window.Handle, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero);
            if (chosen != 0)
            {
                _model.Invoke(chosen);
                Update();
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _timer.Stop();
        Remove();
        _disposed = true;
        if (_icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }

        _window.RemoveHook(WndProc);
        _window.Dispose();
    }

    private const uint NimAdd = 0;
    private const uint NimModify = 1;
    private const uint NimDelete = 2;
    private const uint NimSetVersion = 4;
    private const uint NifMessage = 0x1;
    private const uint NifIcon = 0x2;
    private const uint NifTip = 0x4;
    private const uint NifShowTip = 0x80;
    private const int WmContextMenu = 0x007B;
    private const int NinSelect = 0x0400;
    private const int NinKeySelect = 0x0401;
    private const uint MfString = 0x0;
    private const uint MfGrayed = 0x1;
    private const uint MfSeparator = 0x800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmNoNotify = 0x0080;
    private const uint TpmReturnCommand = 0x0100;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public int CallbackMessage;
        public IntPtr Icon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Tip;

        public uint State;
        public uint StateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Info;

        public uint TimeoutOrVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string InfoTitle;

        public uint InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "AppendMenuW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string? text);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(IntPtr menu, uint item, uint byPosition);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr window, IntPtr parameters);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DestroyIcon(IntPtr icon);
}

/// <summary>Draws the tray icon (plan G15): a memory bar that fills from the bottom, green, amber from 70 % and red from
/// 85 %; grey while automatic work is paused.</summary>
public static class TrayIconPainter
{
    /// <summary>The icon's pixels, ARGB, rows from the top.</summary>
    public static int[] Pixels(int percent, bool paused, int size)
    {
        percent = Math.Clamp(percent, 0, 100);
        var pixels = new int[size * size];
        var left = size / 5;
        var right = size - 1 - (size / 5);
        var top = 0;
        var bottom = size - 1;
        const int frame = unchecked((int)0xFFCBD5E1);
        const int empty = unchecked((int)0xFF1E293B);
        var fill = paused
            ? unchecked((int)0xFF94A3B8)
            : percent >= 85 ? unchecked((int)0xFFEF4444) : percent >= 70 ? unchecked((int)0xFFF59E0B) : unchecked((int)0xFF22C55E);
        var inside = bottom - top - 1;
        var filled = (int)Math.Round(inside * percent / 100.0);
        if (percent > 0 && filled == 0)
        {
            filled = 1;
        }

        for (var y = top; y <= bottom; y++)
        {
            for (var x = left; x <= right; x++)
            {
                var edge = y == top || y == bottom || x == left || x == right;
                int colour;
                if (edge)
                {
                    colour = frame;
                }
                else
                {
                    colour = y >= bottom - filled ? fill : empty;
                }

                pixels[(y * size) + x] = colour;
            }
        }

        return pixels;
    }

    /// <summary>A Windows icon of the small icon size (the caller destroys it).</summary>
    public static IntPtr CreateIcon(int percent, bool paused)
    {
        var size = GetSystemMetrics(49 /* SM_CXSMICON */);
        if (size <= 0)
        {
            size = 16;
        }

        var pixels = Pixels(percent, paused, size);
        var colour = CreateBitmap(size, size, 1, 32, pixels);
        var mask = CreateBitmap(size, size, 1, 1, new byte[((size + 15) / 16) * 2 * size]);
        try
        {
            var info = new IconInfo { IsIcon = true, Mask = mask, Colour = colour };
            return CreateIconIndirect(ref info);
        }
        finally
        {
            DeleteObject(colour);
            DeleteObject(mask);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool IsIcon;
        public int HotspotX;
        public int HotspotY;
        public IntPtr Mask;
        public IntPtr Colour;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int width, int height, uint planes, uint bitsPerPixel, int[] bits);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int width, int height, uint planes, uint bitsPerPixel, byte[] bits);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref IconInfo info);
}
