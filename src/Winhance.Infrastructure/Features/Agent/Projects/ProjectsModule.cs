using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <summary>Projects, their copies and the work that is only in one of them (agent contract WF-13, WF-14, WF-15, WF-19).</summary>
public sealed class ProjectsModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        services.AddSingleton<ProjectInventoryService>();
        services.AddSingleton<IProjectInventory>(sp => sp.GetRequiredService<ProjectInventoryService>());
        services.AddSingleton<IWorkCoverage>(sp => sp.GetRequiredService<ProjectInventoryService>());
    }
}
