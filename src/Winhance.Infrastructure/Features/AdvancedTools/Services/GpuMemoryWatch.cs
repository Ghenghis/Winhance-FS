using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using static Winhance.Infrastructure.Features.AdvancedTools.Services.MemoryNative;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>A program with app windows, as the graphics memory watch sees it.</summary>
/// <param name="Minimized">Every app window of it is minimized.</param>
public sealed record ProgramWindowLook(int ProcessId, long CreateTime, string Name, string? Title, bool Minimized);

/// <summary>
/// Plan G10: every minute, hidden and silent (G0), which programs keep dedicated graphics memory while every window of
/// theirs is minimized, and since when. Reads the windows (as Alt+Tab lists them) and the graphics memory counters
/// Task Manager shows; ends or changes nothing. Skips its look while background work is paused.
/// </summary>
public sealed class GpuMemoryWatch : IGpuMemoryWatch, IDisposable
{
    /// <summary>How often it looks.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly Func<IReadOnlyDictionary<int, ulong>> _readGpu;
    private readonly Func<IReadOnlyList<ProgramWindowLook>> _readWindows;
    private readonly Func<DateTime> _utcNow;
    private readonly IBackgroundWork? _work;
    private readonly ILogService? _log;
    private readonly Dictionary<(int Id, long Created), Tracked> _minimized = new();
    private GpuMemoryReader? _reader;
    private Timer? _timer;
    private bool _failedOnce;

    public GpuMemoryWatch(IBackgroundWork? work = null, ILogService? log = null)
        : this(null, null, null, work, log)
    {
    }

    /// <summary>Tests give the graphics memory, the windows and the clock.</summary>
    internal GpuMemoryWatch(
        Func<IReadOnlyDictionary<int, ulong>>? readGpu,
        Func<IReadOnlyList<ProgramWindowLook>>? readWindows,
        Func<DateTime>? utcNow,
        IBackgroundWork? work = null,
        ILogService? log = null)
    {
        _readGpu = readGpu ?? ReadGpu;
        _readWindows = readWindows ?? ReadWindows;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _work = work;
        _log = log;
    }

    public bool Available
    {
        get
        {
            lock (_gate)
            {
                _reader ??= new GpuMemoryReader();
                return _reader.Available;
            }
        }
    }

    public bool IsWatching
    {
        get
        {
            lock (_gate)
            {
                return _timer != null;
            }
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            _timer ??= new Timer(_ => Tick(), null, TimeSpan.FromSeconds(20), Interval);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void Tick()
    {
        if (_work?.IsPaused == true)
        {
            return;
        }

        try
        {
            Sample();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A background look never shows an error (and never ends the app from its timer thread); it is logged
            // once and the next look tries again.
            if (!_failedOnce)
            {
                _failedOnce = true;
                _log?.Log(LogLevel.Warning, $"Graphics memory watch: a look failed: {ex.Message}");
            }
        }
    }

    public void Sample()
    {
        var windows = _readWindows();
        var gpu = _readGpu();
        var now = _utcNow();
        lock (_gate)
        {
            var present = new HashSet<(int, long)>();
            foreach (var w in windows)
            {
                var key = (w.ProcessId, w.CreateTime);
                present.Add(key);
                if (!w.Minimized)
                {
                    _minimized.Remove(key);
                    continue;
                }

                var memory = gpu.TryGetValue(w.ProcessId, out var bytes) ? bytes : 0;
                if (_minimized.TryGetValue(key, out var known))
                {
                    known.Gpu = memory;
                    known.Title = w.Title;
                }
                else
                {
                    _minimized[key] = new Tracked { Since = now, Gpu = memory, Name = w.Name, Title = w.Title };
                }
            }

            // Gone, or no window any more: forgotten (minimized again later starts a new count).
            foreach (var key in _minimized.Keys.Where(k => !present.Contains(k)).ToList())
            {
                _minimized.Remove(key);
            }
        }
    }

    public IReadOnlyList<MinimizedGpuHolder> FindMinimizedHolders(TimeSpan minimizedFor, ulong atLeastBytes)
    {
        var now = _utcNow();
        lock (_gate)
        {
            return _minimized
                .Where(kv => now - kv.Value.Since >= minimizedFor && kv.Value.Gpu >= atLeastBytes && kv.Value.Gpu > 0)
                .Select(kv => new MinimizedGpuHolder(kv.Key.Id, kv.Key.Created, kv.Value.Name, kv.Value.Title, kv.Value.Gpu, kv.Value.Since))
                .OrderByDescending(h => h.GpuMemory)
                .ToList();
        }
    }

    private IReadOnlyDictionary<int, ulong> ReadGpu()
    {
        lock (_gate)
        {
            _reader ??= new GpuMemoryReader();
            return _reader.Read();
        }
    }

    /// <summary>Programs with app windows: their identity (ID and start time), name, a title, and whether all are minimized.</summary>
    private static IReadOnlyList<ProgramWindowLook> ReadWindows()
    {
        var list = new List<ProgramWindowLook>();
        foreach (var (pid, (title, _, minimized)) in MemoryCleanerService.TopWindows())
        {
            if (pid <= 4 || pid == Environment.ProcessId)
            {
                continue;
            }

            var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (h == IntPtr.Zero)
            {
                continue;
            }

            try
            {
                if (!GetProcessTimes(h, out var created, out _, out _, out _))
                {
                    continue;
                }

                var sb = new StringBuilder(1024);
                var len = (uint)sb.Capacity;
                var name = QueryFullProcessImageName(h, 0, sb, ref len) ? System.IO.Path.GetFileName(sb.ToString()) : $"Process {pid}";
                list.Add(new ProgramWindowLook(pid, created, name, title, minimized));
            }
            finally
            {
                CloseHandle(h);
            }
        }

        return list;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            _reader?.Dispose();
            _reader = null;
        }
    }

    private sealed class Tracked
    {
        public DateTime Since { get; init; }

        public ulong Gpu { get; set; }

        public string Name { get; init; } = string.Empty;

        public string? Title { get; set; }
    }
}
