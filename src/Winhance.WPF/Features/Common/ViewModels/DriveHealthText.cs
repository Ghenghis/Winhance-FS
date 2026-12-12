using System.Linq;
using Winhance.Core.Features.Common.Interfaces;

namespace Winhance.WPF.Features.Common.ViewModels;

/// <summary>A disk from the last health check (plan Z16) in one line for the Automatic page.</summary>
public static class DriveHealthText
{
    /// <summary>"Disk 0 (C:) Predator SSD: healthy, 44 °C" or "Disk 1 (D:) WD Blue: warning: 4 bad blocks; ...".</summary>
    public static string Line(DriveHealth disk)
    {
        var state = disk.State switch
        {
            DriveHealthState.Healthy => "healthy",
            DriveHealthState.Watch => "worth watching",
            DriveHealthState.Warning => "WARNING",
            _ => "health not reported",
        };
        var name = disk.Number == DriveHealth.UnnamedDisk || string.IsNullOrWhiteSpace(disk.Name) ? disk.Label : $"{disk.Label} {disk.Name}";
        var temp = disk.Temperature is { } t ? $", {t} °C" : string.Empty;
        var signs = disk.Signs.Count > 0 ? ": " + string.Join("; ", disk.Signs.Take(3)) : string.Empty;
        return $"{name}: {state}{temp}{signs}";
    }
}
