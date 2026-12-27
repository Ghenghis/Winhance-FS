using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>Access problems and lock owners (agent contract WF-11, WF-12, WF-35). The repairs are the app's own (AgentApp).</summary>
public sealed class AccessModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        services.AddSingleton<IAccessProbe, WindowsAccessProbe>();
        services.AddSingleton<ILockOwners, LockOwners>();
        services.AddSingleton<IAccessDiagnosis>(sp => new AccessDiagnosisService(
            sp.GetRequiredService<IVolumeIdentityService>(),
            sp.GetRequiredService<IRepairPlans>(),
            sp.GetRequiredService<IAccessProbe>(),
            sp.GetRequiredService<ILockOwners>(),
            sp.GetService<IVolumeHealth>(),
            sp.GetService<IPathAliases>()));
    }
}
