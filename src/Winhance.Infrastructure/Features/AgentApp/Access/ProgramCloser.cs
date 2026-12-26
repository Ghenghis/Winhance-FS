using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Infrastructure.Features.AdvancedTools.Services;

namespace Winhance.Infrastructure.Features.AgentApp;

/// <summary>Asks programs to close and restarts services, the polite way only (a fake in tests).</summary>
internal interface IProgramCloser
{
    /// <summary>Does what a click on the close button of each of its windows does. The program decides: it may ask to save, or stay open.</summary>
    /// <returns>False when it has no window that can be asked, or one that is waiting for an answer already.</returns>
    bool AskToClose(int processId);

    /// <summary>Stops a service the ordinary way and starts it again.</summary>
    /// <returns>Null when it runs again; else what happened.</returns>
    Task<string?> RestartServiceAsync(string service, CancellationToken cancellationToken);
}

/// <summary>Windows' own way of asking (see <see cref="IProgramCloser"/>). There is no force and no ending of processes in here.</summary>
internal sealed class WindowsProgramCloser : IProgramCloser
{
    private const uint CloseMessage = 0x0010; // WM_CLOSE
    private const uint Stopped = 1;
    private const uint Running = 4;
    private static readonly TimeSpan ServicePatience = TimeSpan.FromSeconds(30);

    public bool AskToClose(int processId)
    {
        var windows = new List<IntPtr>();
        MemoryNative.EnumWindows(
            (window, _) =>
            {
                MemoryNative.GetWindowThreadProcessId(window, out var owner);
                if (owner == processId && MemoryNative.IsAppWindow(window))
                {
                    windows.Add(window);
                }

                return true;
            },
            IntPtr.Zero);

        // A window that does not take input is behind a question of its own ("Save changes?"): that comes first.
        return windows.Count > 0 && windows.TrueForAll(IsWindowEnabled) && windows.ConvertAll(Ask).Contains(true);
    }

    public async Task<string?> RestartServiceAsync(string service, CancellationToken cancellationToken)
    {
        var manager = MemoryNative.OpenSCManager(null, null, 0x1 /* SC_MANAGER_CONNECT */);
        var handle = manager == IntPtr.Zero ? IntPtr.Zero : MemoryNative.OpenService(manager, service, 0x4 | 0x10 | 0x20 /* query, start, stop */);
        try
        {
            if (handle == IntPtr.Zero)
            {
                return "Windows does not let Winhance restart this service.";
            }

            if (!MemoryNative.ControlService(handle, 1 /* SERVICE_CONTROL_STOP */, out _))
            {
                return "The service refused to stop. It was left running.";
            }

            if (!await ReachesAsync(handle, Stopped, cancellationToken).ConfigureAwait(false))
            {
                return "The service has not stopped yet. It was not forced; look at it in Windows' Services.";
            }

            return MemoryNative.StartService(handle, 0, IntPtr.Zero) && await ReachesAsync(handle, Running, CancellationToken.None).ConfigureAwait(false)
                ? null
                : "The service stopped but did not start again. Start it in Windows' Services.";
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                MemoryNative.CloseServiceHandle(handle);
            }

            if (manager != IntPtr.Zero)
            {
                MemoryNative.CloseServiceHandle(manager);
            }
        }
    }

    /// <summary>Puts the request in the window's queue and does not wait for an answer.</summary>
    internal static bool Ask(IntPtr window) => PostMessage(window, CloseMessage, IntPtr.Zero, IntPtr.Zero);

    private static async Task<bool> ReachesAsync(IntPtr service, uint state, CancellationToken cancellationToken)
    {
        for (var until = DateTime.UtcNow + ServicePatience; DateTime.UtcNow < until;)
        {
            if (!MemoryNative.QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<MemoryNative.ServiceStatusProcess>(), out _))
            {
                return false;
            }

            if (status.CurrentState == state)
            {
                return true;
            }

            // Once it was asked to stop, it is waited for and started again even when the user cancels.
            await Task.Delay(250, CancellationToken.None).ConfigureAwait(false);
        }

        return false;
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr window);
}
