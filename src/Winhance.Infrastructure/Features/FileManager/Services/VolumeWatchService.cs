using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Keeps the drive library up to date in the app (agent contract WF-02): Windows says when a volume comes or goes, a
/// burst of such messages counts as one, and the drives are looked at once. A slow check covers what Windows does not
/// announce (a card swapped in its reader, a changed letter, waking from sleep). Silent.
/// </summary>
public sealed class VolumeWatchService : IHostedService, IDisposable
{
    /// <summary>How long the drives must be quiet before they are looked at.</summary>
    internal static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(700);

    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(20);

    private readonly IVolumeIdentityService _volumes;
    private readonly ILogService? _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _bell = new(0, 1);
    private readonly NotifyCallback _callback; // kept alive while Windows holds it
    private IntPtr _registration;
    private Task? _loop;

    public VolumeWatchService(IVolumeIdentityService volumes, ILogService? log = null)
    {
        _volumes = volumes ?? throw new ArgumentNullException(nameof(volumes));
        _log = log;
        _callback = (_, _, _, _, _) =>
        {
            Ring();
            return 0;
        };
    }

    /// <summary>A volume came or went.</summary>
    internal void Ring()
    {
        try
        {
            _bell.Release();
        }
        catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException)
        {
            // already rung, or stopping
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _loop ??= Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        if (_loop != null)
        {
            await Task.WhenAny(_loop, Task.Delay(Timeout.Infinite, cancellationToken)).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        Register();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    _volumes.Current();
                }
                catch (Exception ex)
                {
                    _log?.Log(LogLevel.Warning, "The drives could not be looked at", ex);
                }

                if (await _bell.WaitAsync(Slow, ct).ConfigureAwait(false))
                {
                    while (await _bell.WaitAsync(Settle, ct).ConfigureAwait(false))
                    {
                        // more messages about the same change
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
        finally
        {
            if (_registration != IntPtr.Zero)
            {
                CM_Unregister_Notification(_registration);
                _registration = IntPtr.Zero;
            }
        }
    }

    private void Register()
    {
        var filter = new NotifyFilter
        {
            Size = Marshal.SizeOf<NotifyFilter>(),
            Kind = new Guid("53f5630d-b6bf-11d0-94f2-00a0c91efb8b"), // volumes
        };
        if (CM_Register_Notification(ref filter, IntPtr.Zero, _callback, out _registration) != 0)
        {
            _log?.Log(LogLevel.Info, "Windows gives no notice of drives coming and going; they are checked every 20 seconds");
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        GC.SuppressFinalize(this);
    }

    /// <summary>CM_NOTIFY_FILTER for a device interface class (type 0); its union is 400 bytes.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 416)]
    private struct NotifyFilter
    {
        public int Size;
        public int Flags;
        public int Type;
        public int Reserved;
        public Guid Kind;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint NotifyCallback(IntPtr notification, IntPtr context, int action, IntPtr data, uint size);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Register_Notification(ref NotifyFilter filter, IntPtr context, NotifyCallback callback, out IntPtr registration);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Unregister_Notification(IntPtr registration);
}
