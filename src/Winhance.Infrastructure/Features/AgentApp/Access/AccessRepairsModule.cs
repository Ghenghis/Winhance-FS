using System;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.AgentApp;

/// <summary>What the app can do about an access problem after the user approves it (WF-31, WF-32). Not part of the MCP server.</summary>
public sealed class AccessRepairsModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        if (!inApp)
        {
            return;
        }

        services.AddSingleton<IProgramCloser, WindowsProgramCloser>();
        services.AddSingleton<IRepairOperation>(sp => new RequestCloseOperation(
            sp.GetRequiredService<IVolumeIdentityService>(),
            sp.GetRequiredService<ILockOwners>(),
            sp.GetRequiredService<IProgramCloser>(),
            TimeSpan.FromSeconds(20)));
        services.AddSingleton<IRepairOperation>(sp => new RepairAclOperation(sp.GetRequiredService<IVolumeIdentityService>()));
    }
}
