using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>Jobs, receipts, the reading limit, handoffs and release bundles.</summary>
public sealed class EvidenceModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        services.AddSingleton(_ => new AgentJobs(AgentFiles.Folder("jobs")));
        services.AddSingleton<IAgentJobs>(sp => sp.GetRequiredService<AgentJobs>());
        services.AddSingleton<IAgentJobBoard>(sp => sp.GetRequiredService<AgentJobs>());

        services.AddSingleton(sp => new EvidenceStore(null, sp.GetRequiredService<IAgentJobs>(), sp.GetRequiredService<IVolumeIdentityService>()));
        services.AddSingleton<IEvidenceStore>(sp => sp.GetRequiredService<EvidenceStore>());
        services.AddSingleton(_ => new ReleaseDrafts());
        services.AddSingleton<IEvidenceInputSource>(sp => sp.GetRequiredService<ReleaseDrafts>());
        services.AddSingleton<IEvidenceChecks>(sp => new EvidenceChecks(
            sp.GetRequiredService<EvidenceStore>(), sp.GetRequiredService<IVolumeIdentityService>(), sp.GetRequiredService<IAgentJobBoard>(), sp.GetRequiredService<IReadBudget>(), sp.GetServices<IEvidenceInputSource>(), sp.GetService<IVolumeLeases>()));

        services.AddSingleton<IBuildActivity>(_ => new BuildActivity());
        services.AddSingleton<IReadBudget>(sp => new SharedReadBudget(sp.GetRequiredService<IVolumeIdentityService>(), sp.GetRequiredService<IUsbLinkService>(), sp.GetRequiredService<IBuildActivity>()));
        services.AddSingleton(sp => new ReadPace(sp.GetRequiredService<IReadBudget>(), inApp ? ReadPriority.Interactive : ReadPriority.Background)); // in the app the user waits
        services.AddSingleton(_ => new ResultPager());

        services.AddSingleton<IHermesBridge>(sp => new HermesBridge(sp.GetRequiredService<IVolumeIdentityService>(), sp.GetRequiredService<IEvidenceStore>()));
        services.AddSingleton(sp => new Handoffs(sp.GetRequiredService<IVolumeIdentityService>(), sp.GetRequiredService<IEvidenceStore>(), sp.GetRequiredService<IEvidenceChecks>(), sp.GetRequiredService<IHermesBridge>()));
        services.AddSingleton<IHandoffs>(sp => sp.GetRequiredService<Handoffs>());
        services.AddSingleton<IReleaseBundles>(sp => new ReleaseBundles(sp.GetRequiredService<ReleaseDrafts>(), sp.GetRequiredService<IVolumeIdentityService>(), sp.GetRequiredService<IEvidenceStore>(), sp.GetRequiredService<IEvidenceChecks>()));
    }
}
