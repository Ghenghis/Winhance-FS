using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Reads a disk's USB connection from Windows: from the disk up through its parent devices to the USB port it is on,
/// then the hub's own answer for that port. Hubs and disks are opened with no access rights; nothing is changed.
/// </summary>
public sealed class SystemUsbLinkSource : IUsbLinkSource
{
    internal static readonly Guid DiskInterface = new("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
    private static readonly Guid HubInterface = new("f18a0e88-c30c-11d0-8815-00a0c906bed8");
    private static readonly DevPropKey InstanceId = new(new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), 256);

    public UsbLinkReading Read(int diskNumber)
    {
        var disk = Interfaces(DiskInterface).FirstOrDefault(path => DiskNumber(path) == diskNumber);
        if (disk == null || Node(disk) is not { } node)
        {
            return new UsbLinkReading(false);
        }

        // Up from the disk: the first USB device whose parent is a hub is the enclosure on its port.
        var hubs = new List<UsbHubStep>();
        var hubPaths = Interfaces(HubInterface).Select(p => (Path: p, Node: Node(p))).Where(h => h.Node != null).ToDictionary(h => h.Node!.Value, h => h.Path);
        int? speed = null, flags = null;
        var controller = string.Empty;
        var isUsb = false;
        for (var depth = 0; depth < 32 && CM_Get_Parent(out var parent, node, 0) == 0; depth++)
        {
            if (hubPaths.TryGetValue(parent, out var hub))
            {
                var port = Number(node, 0x1D); // CM_DRP_ADDRESS: the port on the hub
                if (!isUsb)
                {
                    isUsb = true;
                    (speed, flags) = Port(hub, port);
                }

                var id = Id(parent);
                hubs.Insert(0, new UsbHubStep("hub-" + VolumeIdentityService.Hash(id)[..8], Text(parent, 1), port, id.StartsWith(@"USB\ROOT_HUB", StringComparison.OrdinalIgnoreCase)));
            }
            else if (isUsb)
            {
                controller = Text(parent, 1); // the first device above the root hub
                break;
            }

            node = parent;
        }

        return new UsbLinkReading(isUsb) { Controller = controller, Hubs = hubs, Speed = speed, Flags = flags };
    }

    private static (int? Speed, int? Flags) Port(string hub, int port)
    {
        using var handle = SystemVolumeObservationSource.Open(hub);
        if (handle.IsInvalid || port <= 0)
        {
            return (null, null);
        }

        var request = new byte[1024];
        BitConverter.TryWriteBytes(request, port);
        var info = SystemVolumeObservationSource.Ask(handle, 0x220448, request, request.Length); // ..._CONNECTION_INFORMATION_EX
        var v2 = new byte[16];
        BitConverter.TryWriteBytes(v2, port);
        BitConverter.TryWriteBytes(v2.AsSpan(4), v2.Length);
        BitConverter.TryWriteBytes(v2.AsSpan(8), 4); // asks about USB 3
        var more = SystemVolumeObservationSource.Ask(handle, 0x22045C, v2, v2.Length); // ..._CONNECTION_INFORMATION_EX_V2
        return (info is { Length: >= 24 } ? info[23] : null, more is { Length: >= 16 } ? BitConverter.ToInt32(more, 12) : null);
    }

    internal static int? DiskNumber(string path)
    {
        using var handle = SystemVolumeObservationSource.Open(path);
        return !handle.IsInvalid && SystemVolumeObservationSource.Ask(handle, 0x002D1080, null, 12) is { Length: >= 12 } n ? BitConverter.ToInt32(n, 4) : null;
    }

    internal static IReadOnlyList<string> Interfaces(Guid kind)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (CM_Get_Device_Interface_List_Size(out var size, in kind, null, 0) != 0 || size <= 1)
            {
                return Array.Empty<string>();
            }

            var names = new char[size];
            if (CM_Get_Device_Interface_List(in kind, null, names, size, 0) == 0)
            {
                return new string(names).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            }
        }

        return Array.Empty<string>(); // the device list kept changing
    }

    /// <summary>The device behind an interface path.</summary>
    internal static uint? Node(string path)
    {
        var buffer = new byte[1024];
        var size = (uint)buffer.Length;
        var key = InstanceId;
        if (CM_Get_Device_Interface_Property(path, in key, out _, buffer, ref size, 0) != 0)
        {
            return null;
        }

        var id = Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
        return CM_Locate_DevNode(out var node, id, 0) == 0 ? node : null;
    }

    private static string Id(uint node)
    {
        var text = new char[256];
        return CM_Get_Device_ID(node, text, text.Length, 0) == 0 ? new string(text).TrimEnd('\0') : string.Empty;
    }

    internal static string Text(uint node, uint property)
    {
        var buffer = new byte[512];
        var size = (uint)buffer.Length;
        return CM_Get_DevNode_Registry_Property(node, property, out _, buffer, ref size, 0) == 0
            ? Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0')
            : string.Empty;
    }

    internal static int Number(uint node, uint property)
    {
        var buffer = new byte[4];
        var size = 4u;
        return CM_Get_DevNode_Registry_Property(node, property, out _, buffer, ref size, 0) == 0 ? BitConverter.ToInt32(buffer) : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct DevPropKey(Guid group, uint id)
    {
        public readonly Guid Group = group;
        public readonly uint Id = id;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_Interface_List_SizeW")]
    private static extern uint CM_Get_Device_Interface_List_Size(out uint size, in Guid kind, string? device, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_Interface_ListW")]
    private static extern uint CM_Get_Device_Interface_List(in Guid kind, string? device, [Out] char[] buffer, uint size, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_Interface_PropertyW")]
    private static extern uint CM_Get_Device_Interface_Property(string path, in DevPropKey key, out uint type, [Out] byte[] buffer, ref uint size, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Locate_DevNodeW")]
    private static extern uint CM_Locate_DevNode(out uint node, string id, uint flags);

    [DllImport("cfgmgr32.dll")]
    internal static extern uint CM_Get_Parent(out uint parent, uint node, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_IDW")]
    private static extern uint CM_Get_Device_ID(uint node, [Out] char[] buffer, int length, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_DevNode_Registry_PropertyW")]
    private static extern uint CM_Get_DevNode_Registry_Property(uint node, uint property, out uint type, [Out] byte[] buffer, ref uint size, uint flags);
}
