using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.DriveCare;

/// <summary>
/// The USB ports drives were seen on (see <see cref="IPortGuide"/>). A port is a hub and a number, as Windows reports
/// them. It has a place on the case only when the user plugged a drive in and gave it a name. The app remembers the ports;
/// the MCP server only reads them.
/// </summary>
public sealed class PortGuide : IPortGuide
{
    private const int MaxPorts = 200;

    private readonly IVolumeIdentityService _volumes;
    private readonly IVolumeObservationSource _drives;
    private readonly IUsbLinkSource _links;
    private readonly bool _remember;
    private readonly string _file;
    private readonly TimeSpan _poll;
    private readonly object _gate = new();

    public PortGuide(IVolumeIdentityService volumes, IVolumeObservationSource drives, IUsbLinkSource links, bool remember, string? folder = null, TimeSpan? poll = null)
    {
        _volumes = volumes ?? throw new ArgumentNullException(nameof(volumes));
        _drives = drives ?? throw new ArgumentNullException(nameof(drives));
        _links = links ?? throw new ArgumentNullException(nameof(links));
        _remember = remember;
        _file = Path.Combine(folder ?? AgentFiles.Folder("drivecare"), "ports.json");
        _poll = poll ?? TimeSpan.FromMilliseconds(500);
    }

    /// <inheritdoc/>
    public PortGuideView Read()
    {
        var routes = Routes();
        lock (_gate)
        {
            var ports = Merge(routes);
            var now = ports.Values.Select(p =>
            {
                var here = routes.Where(r => r.PortId == p.Id).ToList();
                return p with
                {
                    Drives = here.Select(r => r.Drive).Distinct(StringComparer.CurrentCultureIgnoreCase).ToList(),
                    VolumeIds = here.Select(r => r.VolumeId).ToList(),
                    Load = routes.Where(r => RootOf(r) == p.Controller && r.PortId != p.Id).Select(r => r.Disk).Distinct().Count(),
                };
            });
            return new PortGuideView(
                now.OrderByDescending(p => p.OnThePc).ThenByDescending(p => p.Fastest).ThenBy(p => p.Load).ThenByDescending(p => p.Name.Length > 0).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Id, StringComparer.Ordinal).ToList(),
                Shared(routes));
        }
    }

    /// <inheritdoc/>
    public async Task<UsbPort> LearnAsync(string name, TimeSpan wait, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var label = name.Trim();
        label = label[..Math.Min(label.Length, 60)];
        var before = await Task.Run(Routes, cancellationToken).ConfigureAwait(false);
        var fingerprint = _drives.Fingerprint();
        for (var left = wait; left > TimeSpan.Zero; left -= _poll)
        {
            await Task.Delay(_poll, cancellationToken).ConfigureAwait(false);
            if (_drives.Fingerprint() is var seen && seen == fingerprint)
            {
                continue;
            }

            fingerprint = seen;
            var now = Routes();
            var arrived = now.Where(r => !before.Any(b => b.PortId == r.PortId && b.VolumeId == r.VolumeId)).Select(r => r.PortId).Distinct().ToList();
            before = now; // a drive that was unplugged first counts when it comes back
            if (arrived.Count > 1)
            {
                throw new InvalidOperationException("Drives were plugged into two sockets at once, so it is not certain which one was meant.");
            }

            if (arrived.Count == 1)
            {
                lock (_gate)
                {
                    var ports = Merge(now);
                    ports[arrived[0]] = ports[arrived[0]] with { Name = label };
                    Save(ports);
                }

                return Read().Ports.First(p => p.Id == arrived[0]);
            }
        }

        throw new TimeoutException("No drive was plugged in.");
    }

    /// <inheritdoc/>
    public bool Forget(string portId)
    {
        lock (_gate)
        {
            var ports = Load();
            if (!ports.Remove(portId))
            {
                return false;
            }

            Save(ports);
            return true;
        }
    }

    /// <summary>Where every connected external drive is plugged in.</summary>
    private List<Route> Routes()
    {
        var known = _volumes.Current().Volumes.Where(v => v is { IsOnline: true, IsExternal: true }).ToList();
        var output = new List<Route>();
        foreach (var mount in known.Count == 0 ? Array.Empty<VolumeObservation>() : _drives.Observe())
        {
            var volume = known.FirstOrDefault(v => string.Equals(v.Root, mount.Root, StringComparison.OrdinalIgnoreCase));
            if (volume != null && mount.DiskNumber is { } disk && _links.Read(disk) is { IsUsb: true, Hubs.Count: > 0 } link)
            {
                var hub = link.Hubs[^1];
                output.Add(new Route("port-" + AgentFiles.Hash(hub.Id + ":" + hub.Port), volume.Id, volume.DisplayName, disk, link.Hubs, UsbLinkService.Negotiated(link.Speed, link.Flags)));
            }
        }

        return output;
    }

    /// <summary>The remembered ports with what is seen now; the app saves them when that says something new.</summary>
    private Dictionary<string, UsbPort> Merge(IReadOnlyList<Route> routes)
    {
        var ports = Load();
        var changed = false;
        foreach (var route in routes)
        {
            var hub = route.Hubs[^1];
            var known = ports.GetValueOrDefault(route.PortId);
            if (known == null || known.Fastest < route.Link || DateTime.UtcNow - known.LastUsedUtc > TimeSpan.FromDays(1))
            {
                changed = true;
                ports[route.PortId] = new UsbPort(route.PortId, RootOf(route), hub.Name, hub.Port, hub.IsRoot)
                {
                    Name = known?.Name ?? string.Empty,
                    Fastest = known != null && known.Fastest > route.Link ? known.Fastest : route.Link,
                    LastUsedUtc = DateTime.UtcNow,
                };
            }
        }

        if (changed)
        {
            try
            {
                Save(ports);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // What is seen now is shown all the same; the next look saves it.
            }
        }

        return ports;
    }

    private Dictionary<string, UsbPort> Load() =>
        (AgentFiles.Read<List<UsbPort>>(_file) ?? new List<UsbPort>()).GroupBy(p => p.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    private void Save(Dictionary<string, UsbPort> ports)
    {
        if (_remember)
        {
            AgentFiles.Write(_file, ports.Values.OrderByDescending(p => p.Name.Length > 0).ThenByDescending(p => p.LastUsedUtc).Take(MaxPorts).ToList());
        }
    }

    /// <summary>Two disks or more behind one hub, once per group.</summary>
    private static List<SharedHub> Shared(IReadOnlyList<Route> routes) =>
        routes.SelectMany(r => r.Hubs.Select((hub, depth) => (Route: r, Hub: hub, Depth: depth)).Where(h => !h.Hub.IsRoot))
            .GroupBy(h => h.Hub.Id, StringComparer.Ordinal)
            .Where(g => g.Select(h => h.Route.Disk).Distinct().Count() > 1)
            .OrderByDescending(g => g.Max(h => h.Depth))
            .Select(g => (g.First().Hub.Name, Drives: g.Select(h => h.Route.Drive).Distinct(StringComparer.CurrentCultureIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToList()))
            .DistinctBy(g => string.Join('|', g.Drives))
            .Select(g => new SharedHub(g.Name, g.Drives, $"{string.Join(" and ", g.Drives)} are on one hub ({g.Name}). Used at the same time, they share the one link between that hub and the PC."))
            .ToList();

    private static string RootOf(Route route) => route.Hubs[0].Id;

    private sealed record Route(string PortId, string VolumeId, string Drive, int Disk, IReadOnlyList<UsbHubStep> Hubs, UsbSpeedClass Link);
}
