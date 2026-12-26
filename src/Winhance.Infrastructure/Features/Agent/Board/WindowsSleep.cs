using System;
using System.Runtime.InteropServices;

namespace Winhance.Infrastructure.Features.Agent.Board;

/// <summary>Tells how long the PC has been awake.</summary>
internal static class WindowsSleep
{
    private const int LastWakeTime = 14;

    /// <summary>The time since the PC last woke from sleep; null when it did not sleep since it started, or Windows does not tell.</summary>
    public static TimeSpan? AwakeFor() =>
        CallNtPowerInformation(LastWakeTime, IntPtr.Zero, 0, out var woke, sizeof(long)) == 0 && woke > 0
            ? TimeSpan.FromMilliseconds(Environment.TickCount64) - TimeSpan.FromTicks(woke) // both count from the start of Windows, sleep included
            : null;

    [DllImport("powrprof.dll")]
    private static extern int CallNtPowerInformation(int level, IntPtr input, int inputSize, out long output, int outputSize);
}
