using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>How far a job was at a moment.</summary>
internal sealed record JobSample(DateTime Utc, long Completed);

/// <summary>A job as its file holds it.</summary>
/// <param name="Key">A hash of its kind and key: the key itself may name folders.</param>
/// <param name="Attempt">Goes up each time another worker takes the job over. A worker with another number is stale.</param>
internal sealed record JobRecord(string Id, string Kind, string Key, int Attempt, DateTime StartedUtc)
{
    public AgentJobState State { get; init; }

    /// <summary>Gets until when the worker's program is taken to be alive, in <see cref="AwakeTime"/>; it renews this while it works.</summary>
    public TimeSpan Lease { get; init; }

    /// <summary>Gets why it is being stopped; null when it is not.</summary>
    public string? Stopping { get; init; }

    public DateTime? EndedUtc { get; init; }

    public long Completed { get; init; }

    public long Total { get; init; }

    public string Unit { get; init; } = string.Empty;

    public string? CheckpointRef { get; init; }

    public string? ReasonCode { get; init; }

    public string? Error { get; init; }

    /// <summary>Gets who waits for it, and when their program was last seen, in <see cref="AwakeTime"/>.</summary>
    public IReadOnlyDictionary<string, TimeSpan> Subscribers { get; init; } = new Dictionary<string, TimeSpan>();

    public IReadOnlyList<JobSample> Samples { get; init; } = Array.Empty<JobSample>();

    public bool Active() => EndedUtc == null;
}

/// <summary>
/// The jobs folder shared by every Winhance-FS program of this user. Changes are made while one file is held open
/// exclusively: Windows closes it when a program dies, so a crash never leaves the folder locked.
/// </summary>
internal sealed class AgentJobFiles(string folder)
{
    private const int KeepEnded = 200;

    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

    // Ended jobs never change again, so each is read once.
    private readonly ConcurrentDictionary<string, JobRecord> _ended = new(StringComparer.Ordinal);

    public string Folder { get; } = folder;

    /// <summary>Waits for the folder; the caller changes what it must and disposes it at once.</summary>
    public IDisposable Enter()
    {
        Directory.CreateDirectory(Folder);
        return ExclusiveFile.Open(Path.Combine(Folder, "jobs.gate"));
    }

    public JobRecord? Read(string id)
    {
        if (!AgentFiles.IsId(id, "job-"))
        {
            return null;
        }

        if (_ended.TryGetValue(id, out var ended))
        {
            return ended;
        }

        var file = FileOf(id);
        for (var i = 0; ; i++)
        {
            if (AgentFiles.Read<JobRecord>(file) is { } job)
            {
                if (!job.Active())
                {
                    _ended[id] = job;
                }

                return job;
            }

            // A virus scanner may hold a file for a moment; a job must not look gone because of that.
            if (i == 5 || !File.Exists(file))
            {
                return null;
            }

            Thread.Sleep(20);
        }
    }

    public void Write(JobRecord job) => ExclusiveFile.Retry(() => AgentFiles.Write(FileOf(job.Id), job));

    /// <summary>The job last started for a key; null when there is none.</summary>
    public JobRecord? Last(string key) => AgentFiles.Read<Pointer>(PointerOf(key))?.JobId is { } id ? Read(id) : null;

    public void Point(string key, string id) => ExclusiveFile.Retry(() => AgentFiles.Write(PointerOf(key), new Pointer(id)));

    public string? Result(string id)
    {
        try
        {
            return File.ReadAllText(ResultOf(id));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void WriteResult(string id, string json) => ExclusiveFile.Retry(() => File.WriteAllText(ResultOf(id), json));

    public IReadOnlyList<JobRecord> All()
    {
        var ids = Directory.Exists(Folder)
            ? Directory.EnumerateFiles(Folder, "job-*.json").Select(f => Path.GetFileNameWithoutExtension(f)).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>();
        foreach (var cleared in _ended.Keys.Where(id => !ids.Contains(id)).ToList())
        {
            _ended.TryRemove(cleared, out _);
        }

        return ids.Select(Read).OfType<JobRecord>().ToList();
    }

    /// <summary>Clears jobs that ended long ago, and what a crash left behind. Called while the folder is held.</summary>
    public void Purge(DateTime now)
    {
        foreach (var old in All().Where(j => !j.Active()).OrderByDescending(j => j.EndedUtc).Where((j, i) => i >= KeepEnded || now - j.EndedUtc > KeepFor).ToList())
        {
            Delete(FileOf(old.Id));
            Delete(ResultOf(old.Id));
            if (AgentFiles.Read<Pointer>(PointerOf(old.Key))?.JobId == old.Id)
            {
                Delete(PointerOf(old.Key));
            }

            _ended.TryRemove(old.Id, out _);
        }

        foreach (var left in Directory.EnumerateFiles(Folder, "*.tmp").Where(f => now - File.GetLastWriteTimeUtc(f) > TimeSpan.FromDays(1)).ToList())
        {
            Delete(left);
        }
    }

    private static void Delete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Someone reads it now; the next time clears it.
        }
    }

    private string FileOf(string id) => Path.Combine(Folder, id + ".json");

    private string ResultOf(string id) => Path.Combine(Folder, id + ".result");

    private string PointerOf(string key) => Path.Combine(Folder, "key-" + key + ".json");

    private sealed record Pointer(string JobId);
}

/// <summary>
/// How long Windows has been running without the time it slept, the same for every program. A lease in ordinary time has
/// run out for every job when the PC wakes up, though each worker is still there; this clock stood still with them.
/// </summary>
internal static class AwakeTime
{
    public static TimeSpan Now() => QueryUnbiasedInterruptTime(out var ticks)
        ? TimeSpan.FromTicks((long)ticks)
        : TimeSpan.FromMilliseconds(Environment.TickCount64);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryUnbiasedInterruptTime(out ulong ticks);
}

/// <summary>A file that one program at a time holds open.</summary>
internal static class ExclusiveFile
{
    /// <summary>Opens it, waiting up to 15 seconds while another program has it.</summary>
    public static FileStream Open(string file)
    {
        var until = Environment.TickCount64 + 15_000;
        while (true)
        {
            try
            {
                return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33 && Environment.TickCount64 < until)
            {
                Thread.Sleep(5);
            }
        }
    }

    /// <summary>Does a small file operation again when someone (a reader, a virus scanner) is in its way.</summary>
    public static void Retry(Action action)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && i < 25)
            {
                Thread.Sleep(20);
            }
        }
    }
}
