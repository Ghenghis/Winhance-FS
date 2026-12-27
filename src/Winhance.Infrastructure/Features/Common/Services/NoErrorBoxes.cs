using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>
/// For programs nobody sits in front of: the server an assistant starts, and the tests. When one crashes, whoever started it gets an exit
/// code, and Windows shows no box on the user's screen. Programs it starts inherit that.
/// </summary>
/// <remarks>
/// Windows' shell library changes the error mode of the whole process for a moment and then puts back what it found. Two such calls at
/// once can leave the mode without our bits for good, so the flag of Windows Error Reporting is set too, which nobody else touches, and
/// <c>keep</c> puts the mode back every quarter of a second.
/// </remarks>
public static class NoErrorBoxes
{
    private const uint CriticalErrors = 0x0001;
    private const uint Crashes = 0x0002;
    private const uint OpenFileErrors = 0x8000;
    private const uint NoReportWindow = 32; // WER_FAULT_REPORTING_NO_UI
    private static Timer? _keeper;

    /// <summary>Gets a value indicating whether Windows was told to show no window when this program crashes.</summary>
    public static bool IsSet => WerGetFlags(GetCurrentProcess(), out var flags) == 0 && (flags & NoReportWindow) != 0;

    /// <summary>Gets a value indicating whether the error mode has our bits at this moment.</summary>
    public static bool IsModeSet => (GetErrorMode() & All) == All;

    private static uint All => CriticalErrors | Crashes | OpenFileErrors;

    public static void Set(bool keep = false)
    {
        SetMode();
        _ = WerSetFlags((WerGetFlags(GetCurrentProcess(), out var flags) == 0 ? flags : 0) | NoReportWindow);
        if (keep)
        {
            _keeper ??= new Timer(_ => SetMode(), null, 250, 250);
        }
    }

    private static void SetMode()
    {
        if (!IsModeSet)
        {
            _ = SetErrorMode(GetErrorMode() | All);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetErrorMode();

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern int WerSetFlags(uint flags);

    [DllImport("kernel32.dll")]
    private static extern int WerGetFlags(IntPtr process, out uint flags);
}
