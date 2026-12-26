using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using Winhance.Infrastructure.Features.Agent.DriveCare;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.AgentApp.DriveCare;

/// <summary>Gives and takes letters and folder mounts (the system, or a fake in tests). Only an approved plan uses it.</summary>
public interface IVolumeMounter
{
    /// <summary>Gets why nothing can be changed now; null when it can.</summary>
    string? Problem { get; }

    /// <summary>The volume (<c>\\?\Volume{...}\</c>) mounted at a letter or folder; null when there is none.</summary>
    string? VolumeAt(string mountPoint);

    /// <returns>What Windows said against it; null when it is done.</returns>
    string? Mount(string mountPoint, string volumeName);

    /// <returns>What Windows said against it; null when it is done.</returns>
    string? Unmount(string mountPoint);
}

/// <param name="Name">The device that would be ejected, as Windows calls it.</param>
/// <param name="Disks">Every disk that goes with it (two disks can share one enclosure).</param>
public sealed record EjectTarget(string Name, IReadOnlyList<int> Disks);

/// <summary>Asks Windows to eject a device (the system, or a fake in tests). Only an approved plan uses it.</summary>
public interface IDeviceEjector
{
    /// <summary>What would be ejected with a disk; null when Windows says it cannot be removed.</summary>
    EjectTarget? TargetOf(int diskNumber);

    /// <returns>Why Windows kept the device; null when it was ejected.</returns>
    string? Eject(int diskNumber);
}

/// <summary>Windows' own calls for mount points.</summary>
public sealed class SystemVolumeMounter : IVolumeMounter
{
    public string? Problem => Environment.IsPrivilegedProcess ? null : "Winhance does not run as administrator, which Windows needs for this.";

    public string? VolumeAt(string mountPoint) => SystemRemovableVolumeSource.VolumeName(mountPoint);

    public string? Mount(string mountPoint, string volumeName) => SetVolumeMountPoint(mountPoint, volumeName) ? null : Said();

    public string? Unmount(string mountPoint) => DeleteVolumeMountPoint(mountPoint) ? null : Said();

    private static string Said() => new Win32Exception(Marshal.GetLastWin32Error()).Message;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "SetVolumeMountPointW", SetLastError = true)]
    private static extern bool SetVolumeMountPoint(string mountPoint, string volumeName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "DeleteVolumeMountPointW", SetLastError = true)]
    private static extern bool DeleteVolumeMountPoint(string mountPoint);
}

/// <summary>The "Safely remove" of Windows (CM_Request_Device_Eject): every program may say no, and then nothing happens.</summary>
public sealed class SystemDeviceEjector : IDeviceEjector
{
    private const uint Description = 0x01;
    private const uint Capabilities = 0x10;
    private const int Removable = 0x4;

    public EjectTarget? TargetOf(int diskNumber) => DeviceOf(diskNumber) is { } device
        ? new EjectTarget(SystemUsbLinkSource.Text(device, Description), Disks().Where(d => Above(d.Node).Contains(device)).Select(d => d.Number).Distinct().Order().ToList())
        : null;

    public string? Eject(int diskNumber)
    {
        if (DeviceOf(diskNumber) is not { } device)
        {
            return "Windows says this disk cannot be removed.";
        }

        var name = new char[512];
        var answer = CM_Request_Device_Eject(device, out var veto, name, name.Length, 0);
        return answer == 0 && veto == 0 ? null : VetoText(veto, new string(name).TrimEnd('\0'), answer);
    }

    /// <summary>Windows' reasons (PNP_VETO_TYPE) in words.</summary>
    internal static string VetoText(int veto, string name, uint answer) => veto switch
    {
        1 or 11 => "An old driver does not allow it.",
        2 => "A program has not closed it yet.",
        3 or 4 or 5 when name.Length > 0 => $"It is still in use by {name}.",
        3 or 4 or 5 => "A program still has a file on it open.",
        6 or 7 => "The device or its driver is busy.",
        12 => "Winhance has no right to eject it.",
        _ => $"Windows refused (reason {veto}, code {answer}).",
    };

    /// <summary>The nearest device from the disk up that Windows calls removable: the enclosure or stick.</summary>
    private static uint? DeviceOf(int diskNumber) =>
        Disks().Where(d => d.Number == diskNumber).SelectMany(d => Above(d.Node)).Where(n => (SystemUsbLinkSource.Number(n, Capabilities) & Removable) != 0).Select(n => (uint?)n).FirstOrDefault();

    private static List<(int Number, uint Node)> Disks() =>
        SystemUsbLinkSource.Interfaces(SystemUsbLinkSource.DiskInterface)
            .Select(p => (Number: SystemUsbLinkSource.DiskNumber(p), Node: SystemUsbLinkSource.Node(p)))
            .Where(d => d is { Number: not null, Node: not null })
            .Select(d => (d.Number!.Value, d.Node!.Value))
            .ToList();

    /// <summary>A device and the devices it hangs on.</summary>
    private static IEnumerable<uint> Above(uint node)
    {
        yield return node;
        for (var depth = 0; depth < 32 && SystemUsbLinkSource.CM_Get_Parent(out var parent, node, 0) == 0; depth++)
        {
            yield return node = parent;
        }
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Request_Device_EjectW")]
    private static extern uint CM_Request_Device_Eject(uint node, out int veto, [Out] char[] vetoName, int length, uint flags);
}
