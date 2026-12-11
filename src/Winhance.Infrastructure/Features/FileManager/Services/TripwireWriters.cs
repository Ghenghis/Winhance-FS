using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Bytes a process had written, by process ID and start time.</summary>
internal readonly record struct WriterCount(int ProcessId, long StartTime, string Name, ulong Written);

/// <summary>Finds the program behind file changes (replaced in tests).</summary>
internal interface ITripwireWriters
{
    /// <summary>Programs that have the file open now (Windows Restart Manager); empty when none or unknown.</summary>
    IReadOnlyList<TripwireProgram> Holders(string path);

    /// <summary>Bytes written so far by every process, or null when the process list cannot be read.</summary>
    IReadOnlyList<WriterCount>? WriteCounters();

    /// <summary>The program file of a process, when Windows says.</summary>
    string? PathOf(int processId);
}

/// <summary>
/// Best-effort attribution for the ransomware tripwire. First choice: the Restart Manager (<c>RmGetList</c>), which
/// names the processes that have a file open; a scrambling program has each file open while it writes it, so asking
/// right after a change was seen catches it for larger files and for some small ones. Second choice: the process that
/// wrote by far the most bytes while the files were rewritten (from the kernel's per-process I/O counters, which need
/// no rights over the process). Neither needs Administrator rights for the user's own programs.
/// </summary>
internal sealed class TripwireWriters : ITripwireWriters
{
    private const int ErrorMoreData = 234;

    /// <summary>
    /// Programs that open files only to look at them (search, anti-malware, cloud sync, thumbnails, the shell) and
    /// Winhance itself: never named as the program that rewrote files.
    /// </summary>
    internal static readonly IReadOnlySet<string> Observers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "SearchIndexer.exe", "SearchProtocolHost.exe", "SearchFilterHost.exe", "SearchHost.exe",
        "dllhost.exe", "MsMpEng.exe", "MpDefenderCoreService.exe", "NisSrv.exe", "MsSense.exe", "OneDrive.exe",
        "FileCoAuth.exe", "Dropbox.exe", "GoogleDriveFS.exe", "iCloudDrive.exe", "svchost.exe", "System", "Registry",
        "Memory Compression", "Winhance.exe", "Winhance-FS-MCP.exe", "csrss.exe", "lsass.exe", "services.exe",
        "smss.exe", "wininit.exe", "winlogon.exe", "dwm.exe",
    };

    /// <summary>Whether a process may be named as the writer (not Winhance, not an observer, not the kernel).</summary>
    internal static bool CanBeWriter(int processId, string name) =>
        processId > 4 && processId != Environment.ProcessId && !Observers.Contains(name)
        && !name.StartsWith("Winhance", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The process that wrote the most between two counts, when it stands out: at least <paramref name="minBytes"/>
    /// and at least twice as much as the next one. Observers and Winhance are left out; a process that started after
    /// the first count is compared from zero.
    /// </summary>
    internal static WriterCount? TopWriter(IReadOnlyList<WriterCount> before, IReadOnlyList<WriterCount> after, ulong minBytes)
    {
        var start = before.GroupBy(c => (c.ProcessId, c.StartTime)).ToDictionary(g => g.Key, g => g.First().Written);
        var deltas = after
            .Where(c => CanBeWriter(c.ProcessId, c.Name))
            .Select(c => (Count: c, Delta: c.Written - Math.Min(c.Written, start.GetValueOrDefault((c.ProcessId, c.StartTime)))))
            .OrderByDescending(d => d.Delta)
            .Take(2)
            .ToList();
        if (deltas.Count == 0 || deltas[0].Delta < minBytes || deltas[0].Delta == 0)
        {
            return null;
        }

        if (deltas.Count > 1 && deltas[1].Delta * 2 > deltas[0].Delta)
        {
            return null; // two programs wrote about as much: naming one would be a guess
        }

        return deltas[0].Count with { Written = deltas[0].Delta };
    }

    public IReadOnlyList<TripwireProgram> Holders(string path)
    {
        try
        {
            var key = new StringBuilder(CchRmSessionKey + 1);
            if (RmStartSession(out var session, 0, key) != 0)
            {
                return Array.Empty<TripwireProgram>();
            }

            try
            {
                if (RmRegisterResources(session, 1, new[] { path }, 0, null, 0, null) != 0)
                {
                    return Array.Empty<TripwireProgram>();
                }

                uint count = 0, reasons = 0;
                var rc = RmGetList(session, out var needed, ref count, null, ref reasons);
                if (rc == 0 || (rc == ErrorMoreData && needed == 0))
                {
                    return Array.Empty<TripwireProgram>();
                }

                if (rc != ErrorMoreData)
                {
                    return Array.Empty<TripwireProgram>();
                }

                var infos = new RmProcessInfo[needed + 4];
                count = (uint)infos.Length;
                if (RmGetList(session, out _, ref count, infos, ref reasons) != 0)
                {
                    return Array.Empty<TripwireProgram>();
                }

                var list = new List<TripwireProgram>();
                for (var i = 0; i < count; i++)
                {
                    var pid = infos[i].Process.ProcessId;
                    var started = ((long)infos[i].Process.StartHigh << 32) | infos[i].Process.StartLow;
                    var file = PathOf(pid);
                    var name = file != null ? Path.GetFileName(file) : infos[i].AppName ?? $"process {pid}";
                    if (CanBeWriter(pid, name))
                    {
                        list.Add(new TripwireProgram(pid, started, name, file, TripwireAttribution.HeldFilesOpen));
                    }
                }

                return list;
            }
            finally
            {
                RmEndSession(session);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ArgumentException)
        {
            return Array.Empty<TripwireProgram>();
        }
    }

    public IReadOnlyList<WriterCount>? WriteCounters()
    {
        try
        {
            return MemoryNative.ReadProcesses().Select(p => new WriterCount(p.Id, p.CreateTime, p.Name, p.WriteBytes)).ToList();
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or OutOfMemoryException)
        {
            return null;
        }
    }

    public string? PathOf(int processId)
    {
        var h = MemoryNative.OpenProcess(MemoryNative.ProcessQueryLimitedInformation, false, processId);
        if (h == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var size = 1024u;
            var name = new StringBuilder((int)size);
            return MemoryNative.QueryFullProcessImageName(h, 0, name, ref size) ? name.ToString() : null;
        }
        finally
        {
            MemoryNative.CloseHandle(h);
        }
    }

    private const int CchRmSessionKey = 32;

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int ProcessId;
        public uint StartLow;
        public uint StartHigh;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string AppName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string ServiceShortName;

        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;

        [MarshalAs(UnmanagedType.Bool)]
        public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, StringBuilder sessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint fileCount, string[] files, uint applicationCount, RmUniqueProcess[]? applications, uint serviceCount, string[]? services);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] RmProcessInfo[]? processes, ref uint rebootReasons);
}
