using System;

namespace Winhance.Core.Features.Common.Interfaces;

/// <summary>How busy the PC is at one moment. A reading Windows does not give is null, never a made-up zero.</summary>
/// <param name="CpuPercent">All processors together, 0 to 100.</param>
/// <param name="GpuPercent">The busiest engine of the busiest graphics card, 0 to 100.</param>
/// <param name="MemoryUsed">Bytes of memory in use.</param>
/// <param name="MemoryTotal">Bytes of memory Windows can use.</param>
/// <param name="DiskReadPerSecond">Bytes read from all drives.</param>
/// <param name="DiskWritePerSecond">Bytes written to all drives.</param>
/// <param name="DiskBusyPercent">How long the busiest drive was at work, 0 to 100.</param>
/// <param name="NetworkInPerSecond">Bytes received by the busiest network adapter.</param>
/// <param name="NetworkOutPerSecond">Bytes sent by the busiest network adapter.</param>
/// <param name="OwnCpuPercentOfOneCore">What Winhance itself used, 100 being one whole processor core.</param>
/// <param name="OwnBytesPerSecond">What Winhance itself read and wrote.</param>
public sealed record SystemLoad(
    double? CpuPercent,
    double? GpuPercent,
    long MemoryUsed,
    long MemoryTotal,
    double? DiskReadPerSecond,
    double? DiskWritePerSecond,
    double? DiskBusyPercent,
    double? NetworkInPerSecond,
    double? NetworkOutPerSecond,
    double OwnCpuPercentOfOneCore,
    double OwnBytesPerSecond)
{
    /// <summary>Gets the share of memory in use, 0 to 100.</summary>
    public double MemoryPercent => MemoryTotal > 0 ? MemoryUsed * 100.0 / MemoryTotal : 0;

    /// <summary>Gets whether Winhance itself is visibly at work: more than drawing its own window takes.</summary>
    public bool OwnWork => OwnCpuPercentOfOneCore >= 15 || OwnBytesPerSecond >= 256 * 1024;
}

/// <summary>Reads how busy the PC is. Each call covers the time since the call before it.</summary>
public interface ISystemLoadReader : IDisposable
{
    /// <param name="withHelpers">Counts the programs Winhance started (PowerShell, winget, Git) as its own work too.</param>
    SystemLoad Read(bool withHelpers = false);
}
