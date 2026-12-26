using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Paths;

/// <summary>Paths a moved project left behind (agent contract WF-16, WF-17, WF-18, WF-46).</summary>
public sealed class PathsModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        services.TryAddSingleton<IPathSources, SystemPathSources>();
        services.TryAddSingleton<IPathAudit, PathAudit>();
        if (inApp)
        {
            services.AddSingleton<IRepairOperation, PatchRefsOperation>();
        }
    }
}
