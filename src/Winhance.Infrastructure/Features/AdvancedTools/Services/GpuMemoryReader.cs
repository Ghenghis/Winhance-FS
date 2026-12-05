using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>
/// Dedicated GPU memory per process, from Windows' "GPU Process Memory" performance counters (the figures Task Manager
/// shows), read in this process through PDH: no tool or console is started. Instances are named
/// "pid_1234_luid_..._phys_0", one per adapter; they are added up per process. Empty when the counters are unavailable.
/// </summary>
public sealed class GpuMemoryReader : IDisposable
{
    private IntPtr _query;
    private IntPtr _counter;
    private bool _ready;

    public GpuMemoryReader()
    {
        try
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out _query) != 0)
            {
                return;
            }

            if (PdhAddEnglishCounter(_query, @"\GPU Process Memory(*)\Dedicated Usage", IntPtr.Zero, out _counter) != 0)
            {
                PdhCloseQuery(_query);
                _query = IntPtr.Zero;
                return;
            }

            PdhCollectQueryData(_query);
            _ready = true;
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    public bool Available => _ready;

    /// <summary>Dedicated GPU memory by process ID (bytes), for processes that use any.</summary>
    public Dictionary<int, ulong> Read()
    {
        var result = new Dictionary<int, ulong>();
        if (!_ready || PdhCollectQueryData(_query) != 0)
        {
            return result;
        }

        uint size = 0;
        uint count = 0;
        var status = PdhGetRawCounterArray(_counter, ref size, ref count, IntPtr.Zero);
        if (status != PdhMoreData || size == 0)
        {
            return result;
        }

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetRawCounterArray(_counter, ref size, ref count, buffer) != 0)
            {
                return result;
            }

            var step = Marshal.SizeOf<PdhRawCounterItem>();
            for (var i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<PdhRawCounterItem>(buffer + (i * step));
                var name = Marshal.PtrToStringUni(item.Name);
                if (name == null || !name.StartsWith("pid_", StringComparison.Ordinal))
                {
                    continue;
                }

                var end = name.IndexOf('_', 4);
                if (end < 0 || !int.TryParse(name.AsSpan(4, end - 4), out var pid) || item.Value.FirstValue <= 0)
                {
                    continue;
                }

                result[pid] = (result.TryGetValue(pid, out var sum) ? sum : 0) + (ulong)item.Value.FirstValue;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return result;
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero)
        {
            PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }

        _ready = false;
    }

    private const uint PdhMoreData = 0x800007D2;

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhRawCounter
    {
        public uint CStatus;
        public long TimeStamp;
        public long FirstValue;
        public long SecondValue;
        public uint MultiCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhRawCounterItem
    {
        public IntPtr Name;
        public PdhRawCounter Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? source, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetRawCounterArray(IntPtr counter, ref uint bufferSize, ref uint itemCount, IntPtr items);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
