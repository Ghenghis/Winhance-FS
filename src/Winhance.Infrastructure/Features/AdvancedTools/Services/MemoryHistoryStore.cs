using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Winhance.Core.Features.AdvancedTools.Interfaces;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>
/// The memory history files: one per day (<c>memory-history-yyyyMMdd.bin</c>), appended one sample at a time, so a crash
/// loses at most the sample being written (a cut-off record at the end is ignored when reading). Numbers are stored as
/// variable-length integers in kilobytes; each process's name is written once per file. About 11 MB a week.
/// </summary>
public static class MemoryHistoryStore
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("WFSMH1\n");
    private const byte DefineRecord = 1;
    private const byte SampleRecord = 2;

    public static string DefaultFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance-FS", "memory-history");

    public static string FileFor(string folder, DateTime day) => Path.Combine(folder, $"memory-history-{day:yyyyMMdd}.bin");

    /// <summary>One sample: the system's figures and the recorded processes.</summary>
    public sealed record Sample(DateTime Time, SystemPoint System, IReadOnlyList<(HistoryProcess Process, ProcessPoint Point)> Processes);

    /// <summary>Appends samples to their days' files. <paramref name="defined"/> tracks the processes already named in each file.</summary>
    public static void Append(string folder, IEnumerable<Sample> samples, Dictionary<string, Dictionary<(int, long), int>> defined)
    {
        Directory.CreateDirectory(folder);
        foreach (var day in samples.GroupBy(s => s.Time.Date))
        {
            var path = FileFor(folder, day.Key);
            using var buffer = new MemoryStream();
            var fresh = !File.Exists(path) || new FileInfo(path).Length == 0;
            if (fresh)
            {
                buffer.Write(Magic);
                defined.Remove(path);
            }
            else if (!defined.ContainsKey(path))
            {
                // Written by an earlier run today: continue its numbering of processes.
                defined[path] = ReadDefinitions(path);
            }

            var keys = defined.TryGetValue(path, out var known) ? known : defined[path] = new Dictionary<(int, long), int>();
            foreach (var sample in day)
            {
                foreach (var (process, _) in sample.Processes)
                {
                    if (!keys.ContainsKey((process.Id, process.CreateTime)))
                    {
                        var id = keys.Count + 1;
                        keys[(process.Id, process.CreateTime)] = id;
                        buffer.WriteByte(DefineRecord);
                        WriteVar(buffer, (ulong)id);
                        WriteVar(buffer, (ulong)Math.Max(0, process.Id));
                        WriteVar(buffer, (ulong)Math.Max(0, process.CreateTime));
                        var name = Encoding.UTF8.GetBytes(process.Name);
                        WriteVar(buffer, (ulong)name.Length);
                        buffer.Write(name);
                    }
                }

                buffer.WriteByte(SampleRecord);
                WriteVar(buffer, (ulong)new DateTimeOffset(sample.Time).ToUnixTimeSeconds());
                WriteVar(buffer, sample.System.Available / 1024);
                WriteVar(buffer, sample.System.Commit / 1024);
                WriteVar(buffer, sample.System.KernelPaged / 1024);
                WriteVar(buffer, sample.System.KernelNonPaged / 1024);
                WriteVar(buffer, (ulong)sample.Processes.Count);
                foreach (var (process, point) in sample.Processes)
                {
                    WriteVar(buffer, (ulong)keys[(process.Id, process.CreateTime)]);
                    WriteVar(buffer, point.PrivateBytes / 1024);
                    WriteVar(buffer, point.WorkingSet / 1024);
                    WriteVar(buffer, (ulong)Math.Round(Math.Clamp(point.CpuPercent, 0, 100) * 10));
                    WriteVar(buffer, (ulong)Math.Max(0, point.Handles));
                    WriteVar(buffer, (ulong)Math.Max(0, point.Threads));
                    WriteVar(buffer, point.GpuMemory / 1024);
                }
            }

            using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            buffer.Position = 0;
            buffer.CopyTo(file);
        }
    }

    /// <summary>Everything recorded between two times, from the files of the days in between.</summary>
    public static MemoryHistoryRange Read(string folder, DateTime from, DateTime to)
    {
        var system = new List<SystemPoint>();
        var series = new Dictionary<(int, long), (HistoryProcess Process, List<ProcessPoint> Points)>();
        if (Directory.Exists(folder))
        {
            for (var day = from.Date; day <= to.Date; day = day.AddDays(1))
            {
                var path = FileFor(folder, day);
                if (File.Exists(path))
                {
                    ReadFile(path, from, to, system, series);
                }
            }
        }

        return new MemoryHistoryRange(
            from,
            to,
            system.OrderBy(p => p.Time).ToList(),
            series.Values.Select(v => new ProcessHistory(v.Process, v.Points.OrderBy(p => p.Time).ToList())).ToList());
    }

    /// <summary>Merges samples kept in memory (not yet written) into a range read from the files.</summary>
    public static MemoryHistoryRange Merge(MemoryHistoryRange range, IEnumerable<Sample> pending)
    {
        var system = range.System.ToList();
        var series = range.Processes.ToDictionary(p => (p.Process.Id, p.Process.CreateTime), p => (p.Process, Points: p.Points.ToList()));
        foreach (var sample in pending.Where(s => s.Time >= range.From && s.Time <= range.To))
        {
            system.Add(sample.System);
            foreach (var (process, point) in sample.Processes)
            {
                var key = (process.Id, process.CreateTime);
                if (!series.TryGetValue(key, out var entry))
                {
                    entry = (process, new List<ProcessPoint>());
                    series[key] = entry;
                }

                entry.Points.Add(point);
            }
        }

        return range with
        {
            System = system.OrderBy(p => p.Time).ToList(),
            Processes = series.Values.Select(v => new ProcessHistory(v.Process, v.Points.OrderBy(p => p.Time).ToList())).ToList(),
        };
    }

    /// <summary>Deletes day files older than <paramref name="keep"/>.</summary>
    public static int Prune(string folder, DateTime now, TimeSpan keep)
    {
        if (!Directory.Exists(folder))
        {
            return 0;
        }

        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "memory-history-*.bin"))
        {
            var stamp = Path.GetFileNameWithoutExtension(file)["memory-history-".Length..];
            if (DateTime.TryParseExact(stamp, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day < now.Date - keep)
            {
                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Tried again at the next prune.
                }
            }
        }

        return removed;
    }

    public static long TotalBytes(string folder) => Directory.Exists(folder)
        ? Directory.EnumerateFiles(folder, "memory-history-*.bin").Sum(f => new FileInfo(f).Length)
        : 0;

    private static Dictionary<(int, long), int> ReadDefinitions(string path)
    {
        var system = new List<SystemPoint>();
        var series = new Dictionary<(int, long), (HistoryProcess, List<ProcessPoint>)>();
        return ReadFile(path, DateTime.MaxValue, DateTime.MinValue, system, series);
    }

    /// <summary>Reads one day file; returns its process numbering. A cut-off record at the end is ignored.</summary>
    private static Dictionary<(int, long), int> ReadFile(string path, DateTime from, DateTime to, List<SystemPoint> system, Dictionary<(int, long), (HistoryProcess Process, List<ProcessPoint> Points)> series)
    {
        var numbering = new Dictionary<(int, long), int>();
        var byNumber = new Dictionary<int, HistoryProcess>();
        byte[] data;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            data = new byte[stream.Length];
            stream.ReadExactly(data);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return numbering;
        }

        if (data.Length < Magic.Length || !data.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            return numbering;
        }

        var at = Magic.Length;
        try
        {
            while (at < data.Length)
            {
                var kind = data[at++];
                if (kind == DefineRecord)
                {
                    var id = (int)ReadVar(data, ref at);
                    var pid = (int)ReadVar(data, ref at);
                    var created = (long)ReadVar(data, ref at);
                    var length = (int)ReadVar(data, ref at);
                    if (at + length > data.Length)
                    {
                        break;
                    }

                    var name = Encoding.UTF8.GetString(data, at, length);
                    at += length;
                    var process = new HistoryProcess(name, pid, created);
                    byNumber[id] = process;
                    numbering[(pid, created)] = id;
                }
                else if (kind == SampleRecord)
                {
                    var time = DateTimeOffset.FromUnixTimeSeconds((long)ReadVar(data, ref at)).LocalDateTime;
                    var point = new SystemPoint(time, ReadVar(data, ref at) * 1024, ReadVar(data, ref at) * 1024, ReadVar(data, ref at) * 1024, ReadVar(data, ref at) * 1024);
                    var count = (int)ReadVar(data, ref at);
                    var entries = new List<(int Id, ProcessPoint Point)>(count);
                    for (var i = 0; i < count; i++)
                    {
                        var id = (int)ReadVar(data, ref at);
                        entries.Add((id, new ProcessPoint(
                            time,
                            ReadVar(data, ref at) * 1024,
                            ReadVar(data, ref at) * 1024,
                            ReadVar(data, ref at) / 10.0,
                            (int)ReadVar(data, ref at),
                            (int)ReadVar(data, ref at),
                            ReadVar(data, ref at) * 1024)));
                    }

                    // Only a complete record is used.
                    if (time < from || time > to)
                    {
                        continue;
                    }

                    system.Add(point);
                    foreach (var (id, p) in entries)
                    {
                        if (!byNumber.TryGetValue(id, out var process))
                        {
                            continue;
                        }

                        var key = (process.Id, process.CreateTime);
                        if (!series.TryGetValue(key, out var entry))
                        {
                            entry = (process, new List<ProcessPoint>());
                            series[key] = entry;
                        }

                        entry.Points.Add(p);
                    }
                }
                else
                {
                    break; // damaged: what was read so far stands
                }
            }
        }
        catch (EndOfStreamException)
        {
            // The last record was cut off (the app stopped while writing it).
        }

        return numbering;
    }

    private static void WriteVar(Stream s, ulong value)
    {
        while (value >= 0x80)
        {
            s.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }

        s.WriteByte((byte)value);
    }

    private static ulong ReadVar(byte[] data, ref int at)
    {
        ulong value = 0;
        var shift = 0;
        while (true)
        {
            if (at >= data.Length || shift > 63)
            {
                throw new EndOfStreamException();
            }

            var b = data[at++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return value;
            }

            shift += 7;
        }
    }
}
