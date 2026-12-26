using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.AgentApp.DriveCare;

/// <summary>Drive care in the app: the changes a user can approve (WF-27, WF-33, WF-34, WF-38) and what they need.</summary>
public sealed class DriveCareAppModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        if (!inApp)
        {
            return;
        }

        services.TryAddSingleton<IDiskVerdict>(sp => new DriveHealthVerdict(sp.GetService<IDriveHealthService>()));
        services.TryAddSingleton<IVolumeFacts, SystemVolumeFacts>();
        services.TryAddSingleton<IVolumeMounter, SystemVolumeMounter>();
        services.TryAddSingleton<IDeviceEjector, SystemDeviceEjector>();
        services.TryAddSingleton<IDriveUsers, DriveUsers>();
        services.TryAddSingleton(_ => new DriveCareSettings());
        Add<EjectOperation>(services);
        Add<RestoreLetterOperation>(services);
        Add<FolderMountOperation>(services);
        Add<GuardBackupOperation>(services);
    }

    private static void Add<TOperation>(IServiceCollection services)
        where TOperation : class, IRepairOperation
    {
        services.TryAddSingleton<TOperation>();
        services.AddSingleton<IRepairOperation>(sp => sp.GetRequiredService<TOperation>());
    }
}

/// <summary>What the drive health check (SMART and the event log, every six hours) said about a disk.</summary>
public sealed class DriveHealthVerdict(IDriveHealthService? health) : IDiskVerdict
{
    public string? Concern(int diskNumber, DateTime attachedUtc)
    {
        // An older answer is about whatever disk had this number then.
        var report = health?.Current;
        var disk = report?.Checked >= attachedUtc ? report.Disks.FirstOrDefault(d => d.Number == diskNumber) : null;
        return disk is { State: DriveHealthState.Warning or DriveHealthState.Watch } ? $"The drive health check noticed: {string.Join("; ", disk.Signs.Take(3))}." : null;
    }
}
