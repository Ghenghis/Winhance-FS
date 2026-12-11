using System;
using System.Linq;
using Microsoft.Win32;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>
/// The on/off switch Windows keeps for Run items and Startup folder items under
/// <c>Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved</c> (<c>Run</c>, <c>Run32</c>,
/// <c>StartupFolder</c>; in HKCU for the user's items, in HKLM for everyone's). Task Manager and Settings → Apps →
/// Startup read and write the same values, so they agree with what is done here. A value is 12 bytes: the first byte
/// is even when the item is on (02) and odd when off (03), and an item turned off keeps the time it was turned off in
/// bytes 4 to 11. No value means on. The item itself (the Run value, the shortcut) is never touched.
/// </summary>
public static class StartupApproved
{
    /// <summary>The key under HKCU or HKLM.</summary>
    public const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";

    /// <summary>Whether a value means "on" (no value, or an even first byte).</summary>
    public static bool IsEnabled(byte[]? value) => value is not { Length: > 0 } || (value[0] & 1) == 0;

    /// <summary>The value Task Manager writes when it turns an item on.</summary>
    public static byte[] EnabledValue() => new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    /// <summary>The value Task Manager writes when it turns an item off at <paramref name="utc"/>.</summary>
    public static byte[] DisabledValue(DateTime utc)
    {
        var value = new byte[12];
        value[0] = 3;
        BitConverter.GetBytes(utc.ToFileTimeUtc()).CopyTo(value, 4);
        return value;
    }

    /// <summary>Reads the switch of <paramref name="name"/> under <paramref name="sub"/> (<c>Run</c>, <c>Run32</c>,
    /// <c>StartupFolder</c>); null when there is none.</summary>
    public static byte[]? Read(RegistryKey root, string sub, string name)
    {
        using var key = root.OpenSubKey($@"{KeyPath}\{sub}");
        return key?.GetValue(name) as byte[];
    }

    /// <summary>Writes the switch; null removes it (which Windows reads as "on", as before the first change).</summary>
    public static void Write(RegistryKey root, string sub, string name, byte[]? value)
    {
        if (value == null)
        {
            using var existing = root.OpenSubKey($@"{KeyPath}\{sub}", writable: true);
            existing?.DeleteValue(name, throwOnMissingValue: false);
            return;
        }

        using var key = root.CreateSubKey($@"{KeyPath}\{sub}", writable: true);
        key.SetValue(name, value, RegistryValueKind.Binary);
    }

    /// <summary>Whether two values are the same bytes (both null counts as the same).</summary>
    public static bool Same(byte[]? a, byte[]? b) => a == null ? b == null : b != null && a.SequenceEqual(b);
}
