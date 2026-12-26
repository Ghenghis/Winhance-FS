using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Storage;

/// <summary>Storage plans (agent contract WF-20, WF-21, WF-22, WF-24).</summary>
public sealed class StorageModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        services.TryAddSingleton<IStorageMeter, WindowsStorageMeter>();
        services.TryAddSingleton<IModelProgramProbe, ModelProgramProbe>();
        services.TryAddSingleton(_ => new StoragePlanStore());
        services.TryAddSingleton<IStoragePlanner, StoragePlanner>();
    }
}
