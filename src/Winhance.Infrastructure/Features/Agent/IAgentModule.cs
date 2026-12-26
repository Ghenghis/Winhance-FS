using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.Core.Features.Common.Interfaces;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>
/// Registers one area of the agent contract. Every module of this assembly is found by itself: an area adds a class,
/// not a line in a shared file.
/// </summary>
public interface IAgentModule
{
    /// <param name="inApp">True in the app; false in the MCP server, which only reads and writes proposals.</param>
    void Register(IServiceCollection services, bool inApp);
}

public static class AgentServices
{
    /// <summary>Adds what the agent contract needs, in the app and in the MCP server alike.</summary>
    public static IServiceCollection AddAgentContract(this IServiceCollection services, bool inApp)
    {
        // Drives by identity (WF-01 to WF-03, WF-08). Only the app saves what is learned.
        services.TryAddSingleton<IVolumeObservationSource, SystemVolumeObservationSource>();
        services.TryAddSingleton<IUsbLinkSource, SystemUsbLinkSource>();
        services.TryAddSingleton<IVolumeIdentityService>(sp => new VolumeIdentityService(sp.GetRequiredService<IVolumeObservationSource>(), new VolumeIdentityStore(), sp.GetService<ILogService>(), remember: inApp));
        services.TryAddSingleton<IUsbLinkService, UsbLinkService>();

        foreach (var type in typeof(AgentServices).Assembly.GetTypes()
                     .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IAgentModule).IsAssignableFrom(t))
                     .OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            ((IAgentModule)Activator.CreateInstance(type)!).Register(services, inApp);
        }

        // Used by several areas; a module may have registered a fuller one already.
        services.TryAddSingleton<IAgentJobs, AgentJobs>();
        services.TryAddSingleton<IEvidenceStore>(_ => new EvidenceStore());
        services.TryAddSingleton<IRepairPlans>(_ => new RepairPlanStore());
        return services;
    }
}
