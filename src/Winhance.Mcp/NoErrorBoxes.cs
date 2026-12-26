using System.Runtime.InteropServices;

namespace Winhance.Mcp;

/// <summary>The server has no window, and an assistant started it: whatever goes wrong is said in a reply or in its exit code, and
/// Windows shows no error box for it.</summary>
internal static class NoErrorBoxes
{
    /// <summary>SEM_FAILCRITICALERRORS, SEM_NOGPFAULTERRORBOX, SEM_NOOPENFILEERRORBOX.</summary>
    public static void Set() => _ = SetErrorMode(0x0001 | 0x0002 | 0x8000);

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);
}
