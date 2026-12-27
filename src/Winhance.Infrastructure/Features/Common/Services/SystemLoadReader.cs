using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Winhance.Core.Features.Common.Interfaces;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>
/// Reads how busy the PC is from Windows' own counters, by their English names so that it works in every language of
/// Windows. A counter that is missing (no graphics driver, counters turned off) leaves its reading empty. Thread-safe.
/// </summary>
public sealed class SystemLoadReader : ISystemLoadReader
{
    private const uint FormatDoubleNoCap = 0x00000200 | 0x00008000;
    private const uint MoreData = 0x800007D2;

    private readonly object _gate = new();
    private readonly Process _self = Process.GetCurrentProcess();
    private IntPtr _query;
    private IntPtr _gpu, _read, _write, _idle, _in, _out;
    private bool _opened, _disposed;
    private int _collected;
    private ulong _idleTime, _busyTime;
    private long _at;
    private TimeSpan _ownCpu;
    private ulong _ownBytes;
    private Dictionary<int, (TimeSpan Cpu, ulong Bytes)> _helpers = new();
    private IntPtr _buffer;
    private uint _bufferSize;

    public SystemLoad Read(bool withHelpers = false)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Open();
            if (_query != IntPtr.Zero && PdhCollectQueryData(_query) == 0)
            {
                _collected++;
            }

            var now = Stopwatch.GetTimestamp();
            var seconds = _at == 0 ? 0 : (now - _at) / (double)Stopwatch.Frequency;
            _at = now;
            var cpu = Cpu();
            var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            GlobalMemoryStatusEx(ref memory);
            var (ownCpu, ownBytes) = Own(seconds);
            if (withHelpers)
            {
                var helpers = Helpers(seconds);
                (ownCpu, ownBytes) = (ownCpu + helpers.CpuOfOneCore, ownBytes + helpers.BytesPerSecond);
            }
            else
            {
                _helpers.Clear();
            }

            double? idle = null;
            foreach (var (name, value) in Values(_idle))
            {
                if (name != "_Total" && (idle == null || value < idle))
                {
                    idle = value;
                }
            }

            return new SystemLoad(
                cpu, Gpu(),
                (long)(memory.TotalPhysical - memory.AvailablePhysical), (long)memory.TotalPhysical,
                Total(_read), Total(_write), idle is { } i ? Math.Clamp(100 - i, 0, 100) : null,
                Busiest(_in), Busiest(_out), ownCpu, ownBytes);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_query != IntPtr.Zero)
            {
                PdhCloseQuery(_query);
            }

            Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
            _self.Dispose();
        }
    }

    private void Open()
    {
        if (_opened)
        {
            return;
        }

        _opened = true;
        if (PdhOpenQuery(null, IntPtr.Zero, out _query) != 0)
        {
            _query = IntPtr.Zero;
            return;
        }

        _gpu = Add(@"\GPU Engine(*)\Utilization Percentage");
        _read = Add(@"\PhysicalDisk(*)\Disk Read Bytes/sec");
        _write = Add(@"\PhysicalDisk(*)\Disk Write Bytes/sec");
        _idle = Add(@"\PhysicalDisk(*)\% Idle Time");
        _in = Add(@"\Network Interface(*)\Bytes Received/sec");
        _out = Add(@"\Network Interface(*)\Bytes Sent/sec");
    }

    private IntPtr Add(string path) => PdhAddEnglishCounter(_query, path, IntPtr.Zero, out var counter) == 0 ? counter : IntPtr.Zero;

    private double? Cpu()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
        {
            return null;
        }

        var all = kernel + user; // the kernel time holds the idle time
        var (idleDelta, allDelta) = (idle - _idleTime, all - _busyTime);
        var first = _busyTime == 0;
        (_idleTime, _busyTime) = (idle, all);
        return first || allDelta == 0 ? null : Math.Clamp(100.0 * (1 - (idleDelta / (double)allDelta)), 0, 100);
    }

    /// <summary>One engine is shared by many programs: their shares are added up, and the busiest engine counts (as in Task Manager).</summary>
    private double? Gpu()
    {
        Dictionary<string, double>? engines = null;
        foreach (var (name, value) in Values(_gpu))
        {
            var at = name.IndexOf("luid", StringComparison.Ordinal);
            engines ??= new Dictionary<string, double>(StringComparer.Ordinal);
            var engine = at < 0 ? name : name[at..];
            engines[engine] = engines.GetValueOrDefault(engine) + value;
        }

        if (engines == null)
        {
            return null;
        }

        var most = 0.0;
        foreach (var value in engines.Values)
        {
            most = Math.Max(most, value);
        }

        return Math.Min(100, most);
    }

    private double? Total(IntPtr counter)
    {
        foreach (var (name, value) in Values(counter))
        {
            if (name == "_Total")
            {
                return Math.Max(0, value);
            }
        }

        return null;
    }

    /// <summary>Not the sum: what goes through a virtual switch or a VPN passes the real adapter too.</summary>
    private double? Busiest(IntPtr counter)
    {
        double? most = null;
        foreach (var (_, value) in Values(counter))
        {
            most = most is { } m ? Math.Max(m, value) : Math.Max(0, value);
        }

        return most;
    }

    private (double CpuOfOneCore, double BytesPerSecond) Own(double seconds)
    {
        _self.Refresh();
        var cpu = _self.TotalProcessorTime;
        var bytes = GetProcessIoCounters(_self.Handle, out var io) ? io.ReadBytes + io.WriteBytes : _ownBytes;
        var result = seconds <= 0 ? (0, 0) : (100 * (cpu - _ownCpu).TotalSeconds / seconds, (bytes - _ownBytes) / seconds);
        (_ownCpu, _ownBytes) = (cpu, bytes);
        return result;
    }

    /// <summary>What the programs started by Winhance, and those they started, used since the last look.</summary>
    private (double CpuOfOneCore, double BytesPerSecond) Helpers(double seconds)
    {
        var parents = new List<(int Id, int Parent)>();
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1))
        {
            return (0, 0);
        }

        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (var more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
            {
                parents.Add(((int)entry.Id, (int)entry.Parent));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        var family = new HashSet<int> { Environment.ProcessId };
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var (id, parent) in parents)
            {
                grew |= id != 0 && family.Contains(parent) && family.Add(id);
            }
        }

        family.Remove(Environment.ProcessId);
        double cpu = 0, bytes = 0;
        var now = new Dictionary<int, (TimeSpan Cpu, ulong Bytes)>();
        foreach (var id in family)
        {
            try
            {
                using var process = Process.GetProcessById(id);
                var used = (Cpu: process.TotalProcessorTime, Bytes: GetProcessIoCounters(process.Handle, out var io) ? io.ReadBytes + io.WriteBytes : 0);
                now[id] = used;
                var before = _helpers.GetValueOrDefault(id);
                if (used.Cpu >= before.Cpu && used.Bytes >= before.Bytes && seconds > 0)
                {
                    cpu += 100 * (used.Cpu - before.Cpu).TotalSeconds / seconds;
                    bytes += (used.Bytes - before.Bytes) / seconds;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // It has just ended, or may not be read.
            }
        }

        _helpers = now;
        return (cpu, bytes);
    }

    private List<(string Name, double Value)> Values(IntPtr counter)
    {
        var values = new List<(string, double)>();
        if (counter == IntPtr.Zero || _collected < 2)
        {
            return values; // speeds need two moments to compare
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var size = _bufferSize;
            var status = PdhGetFormattedCounterArray(counter, FormatDoubleNoCap, ref size, out var count, _buffer);
            if (status == MoreData)
            {
                _bufferSize = size + 4096;
                _buffer = Marshal.ReAllocHGlobal(_buffer, (IntPtr)_bufferSize);
                continue;
            }

            if (status == 0)
            {
                var step = Marshal.SizeOf<CounterItem>();
                for (var i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<CounterItem>(_buffer + (i * step));
                    if (item.Status <= 1 && double.IsFinite(item.Value) && Marshal.PtrToStringUni(item.Name) is { } name)
                    {
                        values.Add((name, item.Value));
                    }
                }
            }

            break;
        }

        return values;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public IntPtr Name;
        public uint Status;
        public double Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtended;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong Reads, Writes, Others, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Id;
        public IntPtr Heap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string File;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint process);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhOpenQueryW")]
    private static extern uint PdhOpenQuery(string? source, IntPtr user, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhAddEnglishCounterW")]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
    private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint size, out uint count, IntPtr buffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
}
