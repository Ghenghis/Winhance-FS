using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Winhance.WPF.Features.Common.Services;

/// <summary>
/// A plain hidden Win32 window that only receives messages (the tray icon's clicks, "TaskbarCreated").
/// It is not a WPF <see cref="System.Windows.Interop.HwndSource"/> on purpose: an HwndSource gets a WPF render target,
/// and a hidden one never draws again, so after a display change it kept the old Direct3D device alive in the app
/// (512 handles on AMD drivers; found by the 2.3.2 soak).
/// </summary>
internal sealed class MessageWindow : IDisposable
{
    /// <summary>Handles a message; returns true when it was handled (the result is then <paramref name="result"/>).</summary>
    public delegate bool Handler(int message, IntPtr wParam, IntPtr lParam, out IntPtr result);

    private readonly WndProcDelegate _proc; // kept in a field so the garbage collector never frees it while Windows calls it
    private readonly Handler _handler;
    private readonly string _className;
    private bool _disposed;

    public MessageWindow(string name, Handler handler)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _proc = WindowProcedure;
        _className = $"Winhance.MessageWindow.{Environment.ProcessId}.{Guid.NewGuid():N}";
        var instance = GetModuleHandle(null);
        var windowClass = new WindowClass
        {
            Size = (uint)Marshal.SizeOf<WindowClass>(),
            Procedure = Marshal.GetFunctionPointerForDelegate(_proc),
            Instance = instance,
            ClassName = _className,
        };
        if (RegisterClassEx(ref windowClass) == 0)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        // WS_POPUP, never shown; WS_EX_TOOLWINDOW keeps it out of Alt+Tab and the taskbar. A top-level window (not a
        // message-only one) so that it also gets broadcasts such as "TaskbarCreated".
        Handle = CreateWindowEx(0x00000080, _className, name, unchecked((int)0x80000000), 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (Handle == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            UnregisterClass(_className, instance);
            throw new Win32Exception(error);
        }
    }

    public IntPtr Handle { get; private set; }

    private IntPtr WindowProcedure(IntPtr window, int message, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (!_disposed && _handler(message, wParam, lParam, out var result))
            {
                return result;
            }
        }
        catch (Exception)
        {
            // An exception must not cross back into Windows; the message falls through to the default handling.
        }

        return DefWindowProc(window, message, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (Handle != IntPtr.Zero)
        {
            DestroyWindow(Handle);
            Handle = IntPtr.Zero;
        }

        UnregisterClass(_className, GetModuleHandle(null));
    }

    private delegate IntPtr WndProcDelegate(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Size;
        public uint Style;
        public IntPtr Procedure;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string? MenuName;
        public string ClassName;
        public IntPtr SmallIcon;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "RegisterClassExW")]
    private static extern ushort RegisterClassEx(ref WindowClass windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "UnregisterClassW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClass(string className, IntPtr instance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateWindowExW")]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr DefWindowProc(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr window);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW")]
    private static extern IntPtr GetModuleHandle(string? moduleName);
}
