using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using Winhance.Core.Features.AdvancedTools.Interfaces;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>A running process as the startup watch reads it.</summary>
/// <param name="FileName">Its program's file name (<c>OneDrive.exe</c>).</param>
/// <param name="ImagePath">Its program's full path; null when Windows would not say.</param>
/// <param name="StartUtc">When it started; null when Windows would not say.</param>
/// <param name="CpuTime">CPU time it used since it started.</param>
/// <param name="PeakWorkingSet">The most memory it held since it started.</param>
/// <param name="Denied">Windows would not let it be read (an elevated or protected process).</param>
public sealed record ProcessReading(int Id, string FileName, string? ImagePath, DateTime? StartUtc, TimeSpan? CpuTime, long? PeakWorkingSet, bool Denied = false);

/// <summary>What the startup watch reads from Windows; tests give fixed answers.</summary>
public interface IStartupProbe
{
    /// <summary>When the current user signed in to this session.</summary>
    DateTime SignInUtc();

    /// <summary>When Windows started.</summary>
    DateTime BootUtc();

    /// <summary>The processes in this session (and session 0, where boot tasks run) whose program file name is one of
    /// <paramref name="fileNames"/>.</summary>
    IReadOnlyList<ProcessReading> Processes(ISet<string> fileNames);

    /// <summary>Windows' own measure of the last boot (Diagnostics-Performance event 100): when it was logged and how long
    /// the boot took; null when Windows has not logged one or the log cannot be read.</summary>
    (DateTime LoggedUtc, TimeSpan Duration)? LastBootEvent();
}

/// <summary>
/// Boot cost of startup items (plan Z12, G11), measured from each program's own process counters: Windows keeps, for
/// every process, when it started, the CPU time it used and the most memory it held since it started. A program counts
/// as started by this sign-in when its process started between shortly before sign-in (boot tasks) and
/// <see cref="StartWindow"/> after it. Measuring later than <see cref="LateLimit"/> after sign-in keeps the start delay
/// and the peak memory but drops the CPU time, which by then is not a boot cost any more.
/// </summary>
public static class StartupBootCost
{
    /// <summary>A program started later than this after sign-in was started by someone, not by the startup.</summary>
    public static readonly TimeSpan StartWindow = TimeSpan.FromMinutes(5);

    /// <summary>Boot tasks start before sign-in; up to this much before it counts.</summary>
    public static readonly TimeSpan BeforeSignIn = TimeSpan.FromMinutes(10);

    /// <summary>After this, CPU time is not counted as a boot cost.</summary>
    public static readonly TimeSpan LateLimit = TimeSpan.FromMinutes(30);

    /// <summary>What <paramref name="item"/> cost on the boot that signed in at <paramref name="signInUtc"/>.</summary>
    /// <param name="bootUtc">When Windows started (processes from before it are not this boot's), if known.</param>
    public static StartupCost Measure(StartupItem item, IReadOnlyList<ProcessReading> processes, DateTime signInUtc, DateTime measuredUtc, DateTime? bootUtc = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(processes);
        if (!item.Enabled)
        {
            return StartupCost.Of(StartupCostState.Disabled);
        }

        if (!StartupList.IsMeasurable(item.ProgramPath))
        {
            return StartupCost.Of(StartupCostState.NoProgram);
        }

        var mine = processes.Where(p => Matches(item.ProgramPath!, p)).ToList();
        var started = StartedBy(item, mine, signInUtc, bootUtc);
        if (started.Count == 0)
        {
            return StartupCost.Of(mine.Any(p => p.Denied) ? StartupCostState.NoAccess : StartupCostState.NotRunning);
        }

        var first = started.Min(p => p.StartUtc!.Value);
        var late = measuredUtc - signInUtc > LateLimit;
        TimeSpan? cpu = late || started.All(p => p.CpuTime == null)
            ? null
            : TimeSpan.FromTicks(started.Sum(p => p.CpuTime?.Ticks ?? 0));
        long? peak = started.All(p => p.PeakWorkingSet == null) ? null : started.Sum(p => p.PeakWorkingSet ?? 0);
        var over = measuredUtc - first;
        return new StartupCost(StartupCostState.Measured, first - signInUtc, cpu, peak, over < TimeSpan.Zero ? TimeSpan.Zero : over, started.Count);
    }

    /// <summary>The processes of <paramref name="item"/>'s program that this sign-in started (from shortly before it,
    /// for boot tasks, to <see cref="StartWindow"/> after it); none when its program cannot be told.</summary>
    public static IReadOnlyList<ProcessReading> StartedBy(StartupItem item, IReadOnlyList<ProcessReading> processes, DateTime signInUtc, DateTime? bootUtc = null)
    {
        if (!StartupList.IsMeasurable(item.ProgramPath))
        {
            return Array.Empty<ProcessReading>();
        }

        var from = signInUtc - BeforeSignIn;
        if (bootUtc is { } boot && boot > from)
        {
            from = boot;
        }

        var until = signInUtc + StartWindow;
        return processes
            .Where(p => !p.Denied && p.StartUtc is { } s && s >= from && s <= until && Matches(item.ProgramPath!, p))
            .ToList();
    }

    /// <summary>Whether a process runs <paramref name="program"/>: the same full path (a short 8.3 path is compared as
    /// its long form; one that cannot be resolved matches nothing); or the same file name when the item names no
    /// folder or Windows would not tell the process's path.</summary>
    internal static bool Matches(string program, ProcessReading process)
    {
        var fileName = Path.GetFileName(program);
        if (!string.Equals(fileName, process.FileName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (process.ImagePath == null)
        {
            return true;
        }

        if (Path.GetDirectoryName(program) is not { Length: > 0 })
        {
            return true;
        }

        return string.Equals(Normalize(process.ImagePath), Normalize(program), StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string path)
    {
        try
        {
            var full = Path.GetFullPath(path.Trim().Trim('"'));
            if (full.Contains('~'))
            {
                // Possibly a short 8.3 name: Windows gives its long form when the file is there.
                var buffer = new StringBuilder(1024);
                var length = GetLongPathName(full, buffer, buffer.Capacity);
                if (length > 0 && length < buffer.Capacity)
                {
                    return buffer.ToString();
                }
            }

            return full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetLongPathName(string shortPath, StringBuilder longPath, int size);

    /// <summary>Whether the item's last measured boot cost clearly more or less than its boots before (on average).
    /// "Clearly": half as much again (or a third less) and at least 20 MB of memory or a second of CPU.</summary>
    public static StartupTrend TrendOf(IReadOnlyList<StartupCost> boots)
    {
        var measured = boots.Where(b => b.State == StartupCostState.Measured).ToList();
        if (boots.Count == 0 || boots[^1].State != StartupCostState.Measured || measured.Count < 2)
        {
            return StartupTrend.Unknown;
        }

        var last = measured[^1];
        var before = measured.Take(measured.Count - 1).ToList();
        var memory = Compare(last.PeakMemory, before.Select(b => b.PeakMemory), 20L * 1024 * 1024);
        var cpu = Compare(last.CpuTime?.TotalSeconds, before.Select(b => b.CpuTime?.TotalSeconds), 1.0);
        if (memory > 0 || cpu > 0)
        {
            return StartupTrend.Heavier;
        }

        return (memory < 0 && cpu <= 0) || (cpu < 0 && memory <= 0) ? StartupTrend.Lighter : StartupTrend.Steady;
    }

    /// <summary>+1 clearly more than the average before, -1 clearly less, 0 otherwise or unknown.</summary>
    private static int Compare(double? last, IEnumerable<double?> before, double least)
    {
        var known = before.Where(v => v != null).Select(v => v!.Value).ToList();
        if (last is not { } now || known.Count == 0)
        {
            return 0;
        }

        var average = known.Average();
        if (now >= average * 1.5 && now - average >= least)
        {
            return 1;
        }

        return now <= average / 1.5 && average - now >= least ? -1 : 0;
    }

    private static int Compare(long? last, IEnumerable<long?> before, long least) =>
        Compare((double?)last, before.Select(v => (double?)v), least);
}

/// <summary>What the startup watch reads to tell whether a startup program was used (plan G11); tests give fixed answers.</summary>
public interface IStartupUseProbe
{
    /// <summary>The process that owns the window in front (0 when none).</summary>
    int ForegroundProcessId();

    /// <summary>The processes that have an app window now (as Alt+Tab lists them).</summary>
    IReadOnlySet<int> ProcessesWithWindow();
}

/// <summary>Reads the window in front and the app windows from this PC (read only, no window of its own).</summary>
public sealed class SystemStartupUseProbe : IStartupUseProbe
{
    public int ForegroundProcessId()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero)
        {
            return 0;
        }

        MemoryNative.GetWindowThreadProcessId(window, out var pid);
        return pid;
    }

    public IReadOnlySet<int> ProcessesWithWindow() => MemoryCleanerService.TopWindows().Keys.ToHashSet();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
}

/// <summary>Reads sign-in time, boot time, processes and Windows' boot event from this PC (read only, no window).</summary>
public sealed class SystemStartupProbe : IStartupProbe
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int WtsSessionInfo = 24;

    public DateTime BootUtc() => DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>The session's logon time from Terminal Services; when that fails, the start of this session's Explorer;
    /// when that fails too, the boot time.</summary>
    public DateTime SignInUtc()
    {
        try
        {
            if (WTSQuerySessionInformation(IntPtr.Zero, -1, WtsSessionInfo, out var buffer, out var bytes) && buffer != IntPtr.Zero)
            {
                try
                {
                    if (bytes >= Marshal.SizeOf<WtsInfo>())
                    {
                        var info = Marshal.PtrToStructure<WtsInfo>(buffer);
                        if (info.LogonTime > 0)
                        {
                            return DateTime.FromFileTimeUtc(info.LogonTime);
                        }
                    }
                }
                finally
                {
                    WTSFreeMemory(buffer);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ArgumentException)
        {
            // Fall back to Explorer's start.
        }

        var explorer = Processes(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "explorer.exe" })
            .Where(p => p.StartUtc != null && p.ImagePath != null)
            .Select(p => p.StartUtc!.Value)
            .DefaultIfEmpty(BootUtc())
            .Min();
        return explorer;
    }

    public IReadOnlyList<ProcessReading> Processes(ISet<string> fileNames)
    {
        var list = new List<ProcessReading>();
        int session;
        using (var me = Process.GetCurrentProcess())
        {
            session = me.SessionId;
        }

        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    var fileName = p.ProcessName + ".exe";
                    if (!fileNames.Contains(fileName) || (p.SessionId != session && p.SessionId != 0))
                    {
                        continue;
                    }

                    list.Add(Read(p.Id, fileName));
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // It ended while being read.
                }
            }
        }

        return list;
    }

    private static ProcessReading Read(int id, string fileName)
    {
        var handle = MemoryNative.OpenProcess(ProcessQueryLimitedInformation, false, id);
        if (handle == IntPtr.Zero)
        {
            return new ProcessReading(id, fileName, null, null, null, null, Denied: true);
        }

        try
        {
            string? path = null;
            var size = 1024u;
            var text = new StringBuilder((int)size);
            if (MemoryNative.QueryFullProcessImageName(handle, 0, text, ref size))
            {
                path = text.ToString();
            }

            DateTime? start = null;
            TimeSpan? cpu = null;
            if (MemoryNative.GetProcessTimes(handle, out var creation, out _, out var kernel, out var user) && creation > 0)
            {
                start = DateTime.FromFileTimeUtc(creation);
                cpu = TimeSpan.FromTicks(kernel + user);
            }

            long? peak = null;
            if (MemoryNative.GetProcessMemoryInfo(handle, out var counters, (uint)Marshal.SizeOf<MemoryNative.ProcessMemoryCounters>()))
            {
                peak = (long)counters.PeakWorkingSetSize.ToUInt64();
            }

            return new ProcessReading(id, path != null ? Path.GetFileName(path) : fileName, path, start, cpu, peak, Denied: start == null);
        }
        finally
        {
            MemoryNative.CloseHandle(handle);
        }
    }

    /// <summary>The newest event 100 in <c>Microsoft-Windows-Diagnostics-Performance/Operational</c> (needs administrator
    /// rights, which the app has): BootTime is in milliseconds.</summary>
    public (DateTime LoggedUtc, TimeSpan Duration)? LastBootEvent()
    {
        try
        {
            var query = new EventLogQuery("Microsoft-Windows-Diagnostics-Performance/Operational", PathType.LogName, "*[System[(EventID=100)]]")
            {
                ReverseDirection = true,
            };
            using var reader = new EventLogReader(query);
            using var record = reader.ReadEvent();
            if (record?.TimeCreated is not { } created)
            {
                return null;
            }

            return ParseBootEvent(record.ToXml(), created.ToUniversalTime());
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or InvalidOperationException or System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>Reads BootTime (milliseconds) from an event 100's XML.</summary>
    internal static (DateTime LoggedUtc, TimeSpan Duration)? ParseBootEvent(string xml, DateTime loggedUtc)
    {
        var data = XDocument.Parse(xml).Descendants().FirstOrDefault(e => e.Name.LocalName == "Data" && (string?)e.Attribute("Name") == "BootTime");
        return data != null && long.TryParse(data.Value, out var ms) && ms > 0 ? (loggedUtc, TimeSpan.FromMilliseconds(ms)) : null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WtsInfo
    {
        public int State;
        public int SessionId;
        public int IncomingBytes;
        public int OutgoingBytes;
        public int IncomingFrames;
        public int OutgoingFrames;
        public int IncomingCompressedBytes;
        public int OutgoingCompressedBytes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string WinStationName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 17)]
        public string Domain;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 21)]
        public string UserName;

        public long ConnectTime;
        public long DisconnectTime;
        public long LastInputTime;
        public long LogonTime;
        public long CurrentTime;
    }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "WTSQuerySessionInformationW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}
