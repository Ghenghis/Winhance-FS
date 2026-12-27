using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Paths;

/// <summary>Where a folder really is, with every junction, folder link and mounted drive on the way followed. (The app's
/// SafeDirectoryCopy asks the same; the MCP server does not carry that class.)</summary>
internal static class RealPath
{
    private const uint ShareAll = 7;
    private const uint OpenExisting = 3;
    private const uint OpenFolders = 0x02000000;
    private const uint WithVolumeName = 1;
    private const int MaxPath = 32768;

    /// <summary>The path Windows opens for a folder, e.g. <c>E:\Shared\settings</c>; null when it does not tell.</summary>
    /// <param name="byVolume">Names the volume itself instead of its letter, for comparing.</param>
    public static string? Of(string folder, bool byVolume = false)
    {
        using var handle = CreateFile(ExactPath.ForNative(folder), 0, ShareAll, IntPtr.Zero, OpenExisting, OpenFolders, IntPtr.Zero);
        var buffer = new char[MaxPath];
        var length = handle.IsInvalid ? 0 : GetFinalPathNameByHandle(handle, buffer, MaxPath, byVolume ? WithVolumeName : 0);
        if (length is 0 or >= MaxPath)
        {
            return null;
        }

        const string network = @"\\?\UNC\";
        const string local = @"\\?\";
        var path = new string(buffer, 0, (int)length).TrimEnd('\\');
        return path.StartsWith(network, StringComparison.OrdinalIgnoreCase) ? @"\\" + path[network.Length..]
            : path.StartsWith(local, StringComparison.Ordinal) ? path[local.Length..]
            : path;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint length, uint flags);
}
