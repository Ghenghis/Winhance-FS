using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.DriveCare;

/// <summary>Drive care for the app and the MCP server: health, leases, ports, speeds, short names and backup guards
/// (WF-09, WF-25, WF-26, WF-34, WF-38). Nothing here changes a drive.</summary>
public sealed class DriveCareModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        services.TryAddSingleton<IStorageSignalSource, SystemStorageSignals>();
        services.TryAddSingleton<IDiskCounters, SystemDiskCounters>();
        services.TryAddSingleton<IReadSampler, SystemReadSampler>();
        if (!inApp)
        {
            services.TryAddSingleton<IDiskVerdict>(_ => new SavedDiskVerdict());
        }

        services.TryAddSingleton<IVolumeHealth>(sp => new VolumeHealthService(sp.GetRequiredService<IVolumeIdentityService>(), sp.GetRequiredService<IVolumeObservationSource>(), sp.GetRequiredService<IStorageSignalSource>(), sp.GetService<IDiskVerdict>()));
        services.TryAddSingleton<IVolumeLeases>(sp => new VolumeLeases(sp.GetRequiredService<IVolumeIdentityService>(), sp.GetRequiredService<IVolumeHealth>(), log: sp.GetService<ILogService>()));
        services.TryAddSingleton<IPortGuide>(sp => new PortGuide(sp.GetRequiredService<IVolumeIdentityService>(), sp.GetRequiredService<IVolumeObservationSource>(), sp.GetRequiredService<IUsbLinkSource>(), remember: inApp));
        services.TryAddSingleton<ISpeedTest>(sp => new SpeedTest(sp.GetRequiredService<IVolumeIdentityService>(), sp.GetRequiredService<IVolumeObservationSource>(), sp.GetRequiredService<IVolumeHealth>(), sp.GetRequiredService<IVolumeLeases>(), sp.GetRequiredService<IUsbLinkService>(), sp.GetRequiredService<IDiskCounters>(), sp.GetRequiredService<IReadSampler>(), sp.GetRequiredService<IStorageSignalSource>()));
        services.TryAddSingleton<IPathAliases>(sp => new PathAliases(sp.GetRequiredService<IVolumeIdentityService>()));
        services.TryAddSingleton(sp => new BackupGuards(sp.GetRequiredService<IVolumeIdentityService>(), sp.GetRequiredService<IVolumeHealth>()));
        services.TryAddSingleton<IBackupGuards>(sp => sp.GetRequiredService<BackupGuards>());
    }
}
