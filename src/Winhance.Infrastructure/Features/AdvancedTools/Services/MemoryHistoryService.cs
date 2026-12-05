using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using static Winhance.Infrastructure.Features.AdvancedTools.Services.MemoryNative;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>
/// Records memory history in the background (plan G3, Z3): a timer in this process, no window, console or question
/// (G0). Each sample reads every process from one kernel snapshot (no process is opened), the GPU memory counters and
/// the system's memory, and keeps the processes that hold real memory. On battery, samples wait in memory and are
/// written when the PC is plugged in again (no disk activity on battery).
/// </summary>
public sealed class MemoryHistoryService : IMemoryHistoryService, IDisposable
{
    private const ulong MB = 1024 * 1024;

    /// <summary>A process is recorded from this much private memory on (and kept while it holds 10 MB or more).</summary>
    public const ulong RecordFrom = 25 * MB;

    public const int MaxProcessesPerSample = 64;

    /// <summary>Processes that grew this much above their lowest seen are recorded first: leak candidates of any size.</summary>
    public const ulong GrowthToRecord = 8 * MB;

    public const int MaxGrowersPerSample = 24;

    public static readonly TimeSpan Keep = TimeSpan.FromDays(7);

    private static readonly TimeSpan HoldOnBattery = TimeSpan.FromHours(6);

    private readonly string _folder;
    private readonly ILogService? _log;
    private readonly Func<bool> _onBattery;
    private readonly Func<DateTime> _now;
    private readonly object _gate = new();
    private readonly List<MemoryHistoryStore.Sample> _pending = new();
    private readonly Dictionary<string, Dictionary<(int, long), int>> _defined = new();
    private Dictionary<(int, long), long> _lastCpu = new();
    private HashSet<(int, long)> _tracked = new();
    private Dictionary<(int, long), ulong> _lowest = new();
    private long _lastTick;
    private GpuMemoryReader? _gpu;
    private Timer? _timer;
    private int _sampling;
    private DateTime? _newest;
    private DateTime _prunedOn;
    private int _samplesToday;
    private DateTime _today;
    private string? _lastError;

    public MemoryHistoryService(ILogService? log = null)
        : this(MemoryHistoryStore.DefaultFolder, TimeSpan.FromSeconds(30), log)
    {
    }

    public MemoryHistoryService(string folder, TimeSpan interval, ILogService? log = null, Func<bool>? onBattery = null, Func<DateTime>? now = null)
    {
        _folder = folder;
        Interval = interval;
        _log = log;
        _onBattery = onBattery ?? OnBattery;
        _now = now ?? (() => DateTime.Now);
    }

    public TimeSpan Interval { get; }

    public bool IsRecording => _timer != null;

    public event EventHandler? Sampled;

    public string Folder => _folder;

    public void Start()
    {
        lock (_gate)
        {
            if (_timer != null)
            {
                return;
            }

            _gpu ??= new GpuMemoryReader();
            _lastTick = 0;
            _timer = new Timer(_ => Tick(), null, TimeSpan.Zero, Interval);
        }

        _log?.Log(LogLevel.Info, $"Memory history: recording every {Interval.TotalSeconds:0} s to {_folder}");
    }

    public void Stop()
    {
        Timer? timer;
        lock (_gate)
        {
            timer = _timer;
            _timer = null;
        }

        if (timer == null)
        {
            return;
        }

        using (var done = new ManualResetEvent(false))
        {
            if (timer.Dispose(done))
            {
                done.WaitOne(TimeSpan.FromSeconds(5));
            }
        }

        Flush(force: true);
        _log?.Log(LogLevel.Info, "Memory history: stopped");
    }

    public void Dispose()
    {
        Stop();
        _gpu?.Dispose();
    }

    /// <summary>One sample now (the timer calls this; tests may too).</summary>
    public MemoryHistoryStore.Sample? Tick()
    {
        if (Interlocked.Exchange(ref _sampling, 1) == 1)
        {
            return null;
        }

        try
        {
            var sample = TakeSample();
            lock (_gate)
            {
                _pending.Add(sample);
                _newest = sample.Time;
                if (sample.Time.Date != _today)
                {
                    _today = sample.Time.Date;
                    _samplesToday = 0;
                }

                _samplesToday++;
            }

            Flush(force: false);
            if (_prunedOn != sample.Time.Date)
            {
                _prunedOn = sample.Time.Date;
                var removed = MemoryHistoryStore.Prune(_folder, sample.Time, Keep);
                if (removed > 0)
                {
                    _log?.Log(LogLevel.Info, $"Memory history: removed {removed} day file(s) older than {Keep.TotalDays:0} days");
                }
            }

            Sampled?.Invoke(this, EventArgs.Empty);
            return sample;
        }
        catch (Exception ex)
        {
            // A background job never shows an error; it records the last one for the page and the log.
            _lastError = ex.Message;
            _log?.Log(LogLevel.Warning, $"Memory history: sample failed: {ex.Message}");
            return null;
        }
        finally
        {
            Interlocked.Exchange(ref _sampling, 0);
        }
    }

    private MemoryHistoryStore.Sample TakeSample()
    {
        var now = _now();
        var processes = ReadProcesses();
        var elapsed = _lastTick == 0 ? 0 : Stopwatch.GetElapsedTime(_lastTick).Ticks;
        _lastTick = Stopwatch.GetTimestamp();
        var gpu = _gpu?.Read() ?? new Dictionary<int, ulong>();
        var cores = Environment.ProcessorCount;

        var points = new List<(HistoryProcess Process, ProcessPoint Point)>();
        var cpuNow = new Dictionary<(int, long), long>(processes.Count);
        foreach (var p in processes)
        {
            var key = (p.Id, p.CreateTime);
            cpuNow[key] = p.CpuTime;
        }

        // Which processes to keep, at most 64: first those that grew from their lowest seen (leak candidates, whatever
        // their size), then those already recorded (unbroken series), then the largest and the big GPU users. On a busy
        // PC more than 64 processes hold 25 MB, so choosing by size alone would miss a leak in a small program.
        var lowest = new Dictionary<(int, long), ulong>(processes.Count);
        foreach (var p in processes)
        {
            var key = (p.Id, p.CreateTime);
            lowest[key] = _lowest.TryGetValue(key, out var low) ? Math.Min(low, p.PrivateBytes) : p.PrivateBytes;
        }

        _lowest = lowest;
        var eligible = processes.Where(p => p.Id > 4).ToList();
        var growers = eligible
            .Select(p => (p, Grown: p.PrivateBytes - lowest[(p.Id, p.CreateTime)]))
            .Where(x => x.Grown >= GrowthToRecord)
            .OrderByDescending(x => x.Grown)
            .Take(MaxGrowersPerSample)
            .Select(x => x.p);
        var continuing = eligible
            .Where(p => _tracked.Contains((p.Id, p.CreateTime)) && p.PrivateBytes >= 10 * MB)
            .OrderByDescending(p => p.PrivateBytes);
        var large = eligible
            .Where(p => p.PrivateBytes >= RecordFrom || (gpu.TryGetValue(p.Id, out var g) && g >= 100 * MB))
            .OrderByDescending(p => p.PrivateBytes);
        var candidates = growers.Concat(continuing).Concat(large).DistinctBy(p => (p.Id, p.CreateTime)).Take(MaxProcessesPerSample);
        foreach (var p in candidates)
        {
            var key = (p.Id, p.CreateTime);
            var cpu = elapsed > 0 && _lastCpu.TryGetValue(key, out var before)
                ? Math.Clamp(100.0 * (p.CpuTime - before) / elapsed / cores, 0, 100)
                : 0;
            points.Add((
                new HistoryProcess(p.Name, p.Id, p.CreateTime),
                new ProcessPoint(now, p.PrivateBytes, p.WorkingSet, Math.Round(cpu, 1), p.Handles, p.Threads, gpu.TryGetValue(p.Id, out var used) ? used : 0)));
        }

        _lastCpu = cpuNow;
        _tracked = points.Select(x => (x.Process.Id, x.Process.CreateTime)).ToHashSet();

        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        GlobalMemoryStatusEx(ref status);
        var page = (ulong)Environment.SystemPageSize;
        var perf = ReadPerformance();
        var system = perf is { } pf
            ? new SystemPoint(now, status.AvailPhys, pf.CommittedPages * page, pf.PagedPoolPages * page, pf.NonPagedPoolPages * page)
            : new SystemPoint(now, status.AvailPhys, status.TotalPageFile - status.AvailPageFile, 0, 0);
        return new MemoryHistoryStore.Sample(now, system, points);
    }

    /// <summary>Writes the samples waiting in memory, unless the PC runs on battery (then they wait, up to 6 hours).</summary>
    private void Flush(bool force)
    {
        List<MemoryHistoryStore.Sample> batch;
        lock (_gate)
        {
            if (_pending.Count == 0)
            {
                return;
            }

            if (!force && _onBattery())
            {
                var cut = _pending[^1].Time - HoldOnBattery;
                _pending.RemoveAll(s => s.Time < cut);
                return;
            }

            batch = _pending.ToList();
        }

        try
        {
            MemoryHistoryStore.Append(_folder, batch, _defined);
            lock (_gate)
            {
                _pending.RemoveRange(0, Math.Min(batch.Count, _pending.Count));
            }

            _lastError = null;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            // Kept in memory and written with the next sample.
            _lastError = ex.Message;
            _log?.Log(LogLevel.Warning, $"Memory history: could not write: {ex.Message}");
        }
    }

    public MemoryHistoryStatus GetStatus()
    {
        DateTime? oldest = null;
        try
        {
            if (System.IO.Directory.Exists(_folder))
            {
                oldest = System.IO.Directory.EnumerateFiles(_folder, "memory-history-*.bin")
                    .Select(f => System.IO.Path.GetFileNameWithoutExtension(f)["memory-history-".Length..])
                    .Select(s => DateTime.TryParseExact(s, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d : (DateTime?)null)
                    .Where(d => d != null)
                    .Min();
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
        }

        lock (_gate)
        {
            return new MemoryHistoryStatus(IsRecording, oldest ?? _pending.FirstOrDefault()?.Time.Date, _newest, _samplesToday, MemoryHistoryStore.TotalBytes(_folder), _pending.Count > 1, _lastError);
        }
    }

    public Task<MemoryHistoryRange> ReadAsync(DateTime from, DateTime to, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        List<MemoryHistoryStore.Sample> pending;
        lock (_gate)
        {
            pending = _pending.ToList();
        }

        cancellationToken.ThrowIfCancellationRequested();
        return MemoryHistoryStore.Merge(MemoryHistoryStore.Read(_folder, from, to), pending);
    }, cancellationToken);

    public IReadOnlyList<LeakSuspect> FindLeaks(MemoryHistoryRange range) => LeakDetector.Find(range);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    /// <summary>Running on battery (AC line off). Desktops without a battery report the AC line on or unknown.</summary>
    public static bool OnBattery() => GetSystemPowerStatus(out var s) && s.ACLineStatus == 0;
}
