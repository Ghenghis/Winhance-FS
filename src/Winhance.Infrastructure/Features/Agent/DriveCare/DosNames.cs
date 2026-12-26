using System.Runtime.InteropServices;

namespace Winhance.Infrastructure.Features.Agent.DriveCare;

/// <summary>What Windows' short device names (<c>D:</c>, <c>PhysicalDrive1</c>, <c>Scsi3:</c>) stand for.</summary>
internal static class DosNames
{
    /// <summary>The first target of a name, or null when there is no such name.</summary>
    public static string? Target(string name)
    {
        var text = new char[1024];
        var length = QueryDosDevice(name, text, text.Length);
        return length == 0 ? null : new string(text, 0, System.Array.IndexOf(text, '\0') is var end and > 0 ? end : (int)length);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryDosDeviceW", SetLastError = true)]
    private static extern uint QueryDosDevice(string name, [Out] char[] target, int size);
}
