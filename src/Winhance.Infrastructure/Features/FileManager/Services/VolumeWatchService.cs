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
/// Keeps the drive library up to date in the app (agent contract WF-02): Windows says when a volume comes or goes and
/// when the PC wakes up, a burst of such messages counts as one, and the drives are looked at once. A slow check covers
/// what Windows does not announce (a card swapped in its reader, a changed letter); it is quick for a while after waking
/// up, since external disks come back one by one. Silent.
/// </summary>
public sealed class VolumeWatchService : IHostedService, IDisposable
{
    /// <summary>How long the drives must be quiet before they are looked at.</summary>
    internal static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(700);

    /// <summary>The longest a stream of messages can put the look off, so that it is always done within five seconds.</summary>
    internal static readonly TimeSpan MostSettle = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WakingUp = TimeSpan.FromSeconds(30);

    private readonly IVolumeIdentityService _volumes;
    private readonly ILogService? _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _bell = new(0, 1);
    private readonly NotifyCallback _callback; // kept alive while Windows holds it
    private readonly PowerCallback _power;
    private IntPtr _registration;
    private IntPtr _powerRegistration;
    private long _awakeSince = -(long)WakingUp.TotalMilliseconds;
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
        _power = (_, kind, _) =>
        {
            Power(kind);
            return 0;
        };
    }

    /// <summary>Windows says that the PC goes to sleep or woke up; once awake, a drive may have been swapped meanwhile.</summary>
    internal void Power(uint kind)
    {
        if (kind is 0x7 or 0x12) // PBT_APMRESUMESUSPEND, PBT_APMRESUMEAUTOMATIC
        {
            Interlocked.Exchange(ref _awakeSince, Environment.TickCount64);
            Ring();
        }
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

                var wakingUp = Environment.TickCount64 - Interlocked.Read(ref _awakeSince) < WakingUp.TotalMilliseconds;
                if (await _bell.WaitAsync(wakingUp ? Quick : Slow, ct).ConfigureAwait(false))
                {
                    var first = Environment.TickCount64;
                    while (await _bell.WaitAsync(Settle, ct).ConfigureAwait(false) && Environment.TickCount64 - first < MostSettle.TotalMilliseconds)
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

            if (_powerRegistration != IntPtr.Zero)
            {
                PowerUnregisterSuspendResumeNotification(_powerRegistration);
                _powerRegistration = IntPtr.Zero;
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

        var power = new PowerSubscription { Callback = Marshal.GetFunctionPointerForDelegate(_power) };
        if (PowerRegisterSuspendResumeNotification(2 /* a callback */, ref power, out _powerRegistration) != 0)
        {
            _log?.Log(LogLevel.Info, "Windows gives no notice of waking up; the drives are checked every 20 seconds");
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

    /// <summary>DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PowerSubscription
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint PowerCallback(IntPtr context, uint kind, IntPtr setting);

    [DllImport("powrprof.dll")]
    private static extern uint PowerRegisterSuspendResumeNotification(uint flags, ref PowerSubscription subscription, out IntPtr registration);

    [DllImport("powrprof.dll")]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registration);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Register_Notification(ref NotifyFilter filter, IntPtr context, NotifyCallback callback, out IntPtr registration);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Unregister_Notification(IntPtr registration);
}
