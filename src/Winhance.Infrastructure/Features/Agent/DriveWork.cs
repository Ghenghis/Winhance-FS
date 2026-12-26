using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>
/// Long work on drives while their leases are held (agent contract WF-09, WF-27): it does not start on a drive that must
/// be left alone, it stops when a drive goes, moves or has errors, and eject sees who is working. Without leases (tests)
/// it only passes the caller's token on.
/// </summary>
public sealed class DriveWork : IDisposable
{
    private readonly List<IVolumeHold> _holds = new();
    private readonly CancellationTokenSource _stop;

    /// <summary>Takes the leases. Throws <see cref="IOException"/> with a sentence when a drive is not there or must be left alone.</summary>
    /// <param name="volumeIds">The drives; null ones (a network folder) are left out.</param>
    public DriveWork(IVolumeLeases? leases, IEnumerable<string?> volumeIds, VolumeLeaseKind kind, string holder, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var id in leases == null ? Enumerable.Empty<string>() : volumeIds.OfType<string>().Distinct(StringComparer.Ordinal))
            {
                _holds.Add(leases!.Take(id, kind, holder));
            }
        }
        catch
        {
            _holds.ForEach(h => h.Dispose());
            throw;
        }

        _stop = CancellationTokenSource.CreateLinkedTokenSource(_holds.Select(h => h.Lost).Prepend(cancellationToken).ToArray());
    }

    /// <summary>Gets a token cancelled by the caller or when a drive is lost.</summary>
    public CancellationToken Token => _stop.Token;

    /// <summary>Why the work must not go on, in a sentence; null while every drive is as it was.</summary>
    public string? Problem()
    {
        try
        {
            ThrowIfLost();
            return null;
        }
        catch (IOException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Call before using a result: throws <see cref="IOException"/> when a drive was lost meanwhile.</summary>
    public void ThrowIfLost() => _holds.ForEach(h => h.ThrowIfLost());

    public void Dispose()
    {
        _stop.Dispose();
        _holds.ForEach(h => h.Dispose());
    }

    /// <summary>Runs a long read. A result of a drive that went meanwhile is never returned.</summary>
    /// <param name="pace">Holds its reads to the shared reading limit; null reads as fast as the drive can (tests).</param>
    public static async Task<T> ReadAsync<T>(IVolumeLeases? leases, IEnumerable<string?> volumeIds, string holder, Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken, ReadPace? pace = null)
    {
        ArgumentNullException.ThrowIfNull(work);
        using var drives = new DriveWork(leases, volumeIds, VolumeLeaseKind.Read, holder, cancellationToken);
        pace?.Begin(drives.Token);
        try
        {
            var result = await work(drives.Token).ConfigureAwait(false);
            drives.ThrowIfLost();
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            drives.ThrowIfLost();
            throw;
        }
    }
}
