using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.WPF.Features.FileManager.Views;

namespace Winhance.WPF.Features.FileManager.Services
{
    /// <summary>
    /// A global hotkey that opens the quick-search window from any app while Winhance is running (or hides it
    /// again). The first combination no other program owns is used: Ctrl+Alt+Space, Win+Alt+Space, then
    /// Ctrl+Alt+Shift+F. <see cref="Hint"/> tells the user which one.
    /// </summary>
    public sealed class QuickSearchHotkey : IDisposable
    {
        private const int WmHotkey = 0x0312;
        private const int HotkeyId = 0x5746;
        private const uint ModAlt = 0x1;
        private const uint ModControl = 0x2;
        private const uint ModShift = 0x4;
        private const uint ModWin = 0x8;
        private const uint ModNoRepeat = 0x4000;
        private const int ErrorHotkeyAlreadyRegistered = 1409;

        private static readonly (uint Modifiers, uint Key, string Name)[] Candidates =
        {
            (ModControl | ModAlt, 0x20, "Ctrl+Alt+Space"),
            (ModWin | ModAlt, 0x20, "Win+Alt+Space"),
            (ModControl | ModAlt | ModShift, 0x46, "Ctrl+Alt+Shift+F"),
        };

        private static string _hint = string.Empty;
        private readonly HwndSource _source;
        private readonly Func<QuickSearchWindow> _createWindow;
        private QuickSearchWindow? _window;

        private QuickSearchHotkey(HwndSource source, Func<QuickSearchWindow> createWindow, string gesture)
        {
            _source = source;
            _createWindow = createWindow;
            Gesture = gesture;
            _source.AddHook(WndProc);
        }

        /// <summary>Raised when <see cref="Hint"/> changes (WPF binds to static properties through this event).</summary>
        public static event EventHandler<PropertyChangedEventArgs>? StaticPropertyChanged;

        /// <summary>Gets the text shown in the File Browser: "Quick search: Ctrl+Alt+Space", or empty when none is set.</summary>
        public static string Hint
        {
            get => _hint;
            private set
            {
                _hint = value;
                StaticPropertyChanged?.Invoke(null, new PropertyChangedEventArgs(nameof(Hint)));
            }
        }

        /// <summary>Gets the combination in use.</summary>
        public string Gesture { get; }

        /// <summary>Registers the first free combination for <paramref name="owner"/>'s window; null if none is free.</summary>
        public static QuickSearchHotkey? Register(Window owner, Func<QuickSearchWindow> createWindow, ILogService? log)
        {
            var handle = new WindowInteropHelper(owner).Handle;
            var source = handle == IntPtr.Zero ? null : HwndSource.FromHwnd(handle);
            if (source == null)
            {
                return null;
            }

            foreach (var (modifiers, key, name) in Candidates)
            {
                if (RegisterHotKey(handle, HotkeyId, modifiers | ModNoRepeat, key))
                {
                    log?.Log(LogLevel.Info, $"Quick search hotkey: {name}");
                    owner.Closed += (_, _) => UnregisterHotKey(handle, HotkeyId);
                    Hint = $"Quick search: {name}";
                    return new QuickSearchHotkey(source, createWindow, name);
                }

                var error = Marshal.GetLastWin32Error();
                log?.Log(LogLevel.Info, $"Quick search hotkey {name} is not available (Windows error {error}{(error == ErrorHotkeyAlreadyRegistered ? ": another program uses it" : string.Empty)})");
            }

            log?.Log(LogLevel.Warning, "No quick search hotkey could be registered; use the Search tab instead.");
            return null;
        }

        public void Dispose()
        {
            _source.RemoveHook(WndProc);
            UnregisterHotKey(_source.Handle, HotkeyId);
            _window?.Close();
            Hint = string.Empty;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
            {
                if (_window == null)
                {
                    // Esc only hides the window (it is reused); Alt+F4 closes it, and a closed window cannot be shown again.
                    var window = _createWindow();
                    window.Closed += (_, _) =>
                    {
                        if (ReferenceEquals(_window, window))
                        {
                            _window = null;
                        }
                    };
                    _window = window;
                }

                if (_window.IsVisible)
                {
                    _window.Hide();
                }
                else
                {
                    _window.ShowAndFocus();
                }

                handled = true;
            }

            return IntPtr.Zero;
        }
    }
}
