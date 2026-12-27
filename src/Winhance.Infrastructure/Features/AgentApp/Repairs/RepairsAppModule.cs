using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.AgentApp.Repairs;

/// <summary>What runs approved plans: only in the app.</summary>
public sealed class RepairsAppModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        if (!inApp)
        {
            return;
        }

        services.TryAddSingleton(_ => new RepairSeal());
        services.TryAddSingleton<IModelRuntimes, ModelRuntimes>();
        services.AddSingleton(sp => new CopyVerifiedOperation(sp.GetRequiredService<IVolumeIdentityService>(), sp.GetRequiredService<IFileTransferService>(), sp.GetRequiredService<IModelRuntimes>(), sp.GetRequiredService<IEvidenceStore>(), sp.GetRequiredService<RepairSeal>(), sp.GetService<ILogService>()));
        services.AddSingleton<IRepairOperation>(sp => sp.GetRequiredService<CopyVerifiedOperation>());
        services.AddSingleton(sp => new ModelRelocation(sp.GetRequiredService<CopyVerifiedOperation>(), sp.GetRequiredService<IModelRuntimes>(), sp.GetRequiredService<IChangeProposalQueue>()));
        services.TryAddSingleton<IRepairBroker>(sp => new RepairBroker(sp.GetRequiredService<IRepairQueue>(), sp.GetRequiredService<IRepairPlans>(), sp.GetRequiredService<IVolumeIdentityService>(), sp.GetServices<IRepairOperation>(), sp.GetRequiredService<RepairSeal>(), sp.GetService<ILogService>(), leases: sp.GetService<IVolumeLeases>(), coordinator: sp.GetService<IHermesBridge>()));
        services.AddSingleton(sp => new RepairWatchService(sp.GetRequiredService<IRepairQueue>(), sp.GetService<INoticeService>(), sp.GetService<IAutomaticFeatures>(), sp.GetService<ILogService>(),
            atStart: () => (sp.GetRequiredService<IRepairBroker>() as RepairBroker)?.Settle()));
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<RepairWatchService>());
    }
}
