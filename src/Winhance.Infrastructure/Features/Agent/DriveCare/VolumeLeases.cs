using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.DriveCare;

/// <summary>
/// Leases on drives as one small file each, so the app sees what the MCP server works on and the other way round (see
/// <see cref="IVolumeLeases"/>). A lease of a program that ended is dropped. The drives are watched only while this
/// program holds a lease.
/// </summary>
public sealed class VolumeLeases : IVolumeLeases, IDisposable
{
    private static readonly (int Id, DateTime StartUtc) Own = OwnProcess();

    private readonly IVolumeIdentityService _volumes;
    private readonly IVolumeHealth _health;
    private readonly string _folder;
    private readonly TimeSpan _every;
    private readonly ILogService? _log;
    private readonly object _gate = new();
    private readonly List<Hold> _held = new();
    private readonly Timer _watch;

    public VolumeLeases(IVolumeIdentityService volumes, IVolumeHealth health, string? folder = null, TimeSpan? every = null, ILogService? log = null)
    {
        _log = log;
        _volumes = volumes ?? throw new ArgumentNullException(nameof(volumes));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _folder = folder ?? AgentFiles.Folder("leases");
        _every = every ?? TimeSpan.FromSeconds(1);
        _watch = new Timer(_ => Watch());
    }

    /// <inheritdoc/>
    public IVolumeHold Take(string volumeId, VolumeLeaseKind kind, string holder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(holder);
        var volume = _volumes.Current().Volumes.FirstOrDefault(v => v.Id == volumeId);
        if (volume is not { IsOnline: true })
        {
            throw new DriveNotFoundException($"{volume?.DisplayName ?? "The drive"} is not connected.");
        }

        if (_health.Of(volumeId) is { State: VolumeIoState.Stop } health)
        {
            throw new IOException($"{volume.DisplayName} is left alone for now. {health.Reason}");
        }

        var hold = new Hold(this, new VolumeLease("lease-" + Guid.NewGuid().ToString("N"), volumeId, volume.Generation, kind, holder.Trim(), DateTime.UtcNow, Own.Id, Own.StartUtc));
        AgentFiles.Write(FileOf(hold.Lease.Id), hold.Lease);
        lock (_gate)
        {
            _held.Add(hold);
            _watch.Change(_every, Timeout.InfiniteTimeSpan);
        }

        return hold;
    }

    /// <inheritdoc/>
    public IReadOnlyList<VolumeLease> Of(string volumeId)
    {
        var output = new List<VolumeLease>();
        foreach (var file in Directory.Exists(_folder) ? Directory.GetFiles(_folder, "lease-*.json") : Array.Empty<string>())
        {
            if (AgentFiles.Read<VolumeLease>(file) is not { } lease)
            {
                continue;
            }

            if (!IsRunning(lease))
            {
                Delete(file);
            }
            else if (lease.VolumeId == volumeId)
            {
                output.Add(lease);
            }
        }

        return output.OrderBy(l => l.SinceUtc).ToList();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _held.Clear();
        }

        _watch.Dispose();
    }

    /// <summary>Looks at the drives and tells the holders of one that went, moved or had errors.</summary>
    private void Watch()
    {
        List<Hold> held;
        lock (_gate)
        {
            held = _held.ToList();
        }

        try
        {
            foreach (var hold in held.Where(h => !h.Lost.IsCancellationRequested))
            {
                hold.Verdict();
            }
        }
        catch (Exception ex)
        {
            _log?.Log(LogLevel.Warning, "The drives in use could not be looked at", ex);
        }

        lock (_gate)
        {
            if (_held.Count > 0)
            {
                _watch.Change(_every, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private string Look(VolumeLease lease)
    {
        var volume = _volumes.Current().Volumes.FirstOrDefault(v => v.Id == lease.VolumeId);
        if (volume is not { IsOnline: true } || volume.Generation != lease.Generation)
        {
            return "invalidate";
        }

        return DriveRules.Io(true, _health.Of(lease.VolumeId).State == VolumeIoState.Stop) == "go" ? "ok" : "pause_io";
    }

    private void Release(Hold hold)
    {
        lock (_gate)
        {
            _held.Remove(hold);
        }

        Delete(FileOf(hold.Lease.Id));
    }

    private string FileOf(string id) => Path.Combine(_folder, id + ".json");

    private static void Delete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // being read; the next look drops it
        }
    }

    private static bool IsRunning(VolumeLease lease)
    {
        try
        {
            using var process = Process.GetProcessById(lease.ProcessId);
            return Math.Abs((process.StartTime.ToUniversalTime() - lease.ProcessStartUtc).TotalSeconds) < 2;
        }
        catch (ArgumentException)
        {
            return false; // no such program
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return true; // it runs, but Windows does not say since when: keep the lease
        }
    }

    private static (int Id, DateTime StartUtc) OwnProcess()
    {
        using var me = Process.GetCurrentProcess();
        return (me.Id, me.StartTime.ToUniversalTime());
    }

    private sealed class Hold(VolumeLeases owner, VolumeLease lease) : IVolumeHold
    {
        private readonly CancellationTokenSource _lost = new();
        private string? _verdict; // once lost, always lost

        public VolumeLease Lease { get; } = lease;

        public CancellationToken Lost => _lost.Token;

        public string Verdict()
        {
            if (_verdict == null && owner.Look(Lease) is var seen and not "ok")
            {
                _verdict = seen;
                _lost.Cancel();
            }

            return _verdict ?? "ok";
        }

        public void ThrowIfLost()
        {
            switch (Verdict())
            {
                case "invalidate":
                    throw new DriveNotFoundException("The drive was unplugged or got another letter while it was being used.");
                case "pause_io":
                    throw new IOException("Windows logged errors on the drive while it was being used, so the work was stopped.");
            }
        }

        public void Dispose() => owner.Release(this);
    }
}
