using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.Repairs;

/// <summary>The review queue and the copy planner, in the app and in the MCP server. What runs plans is only in the app
/// (see <c>AgentApp/RepairsAppModule</c>).</summary>
public sealed class RepairsModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        services.TryAddSingleton<IRepairQueue>(sp => new RepairQueue(sp.GetRequiredService<IRepairPlans>(), sp.GetRequiredService<IVolumeIdentityService>()));
        services.TryAddSingleton<ICopyPlanner>(sp => new CopyPlanner(sp.GetRequiredService<IVolumeIdentityService>(), sp.GetRequiredService<IRepairPlans>()));
        services.AddSingleton<IEvidenceInputSource>(sp => new CopyInputs(sp.GetRequiredService<IVolumeIdentityService>(), sp.GetRequiredService<IEvidenceStore>()));
    }
}
