using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>Tools, exports, gates, replays, performance, app checks, assets and feedback (WF-39, WF-42 to WF-45, WF-47 to WF-49).</summary>
public sealed class ToolchainModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        services.AddSingleton<IFeedbackInbox>(_ => new FeedbackInbox());
        services.AddSingleton<IProjectSetups>(_ => new ProjectSetups());
        services.AddSingleton<IAppRunSource>(_ => new SystemAppRuns());

        // As with the drive library, only the app writes down what it finds.
        services.AddSingleton<IProjectChecks>(sp => new ProjectChecks(
            sp.GetRequiredService<IVolumeIdentityService>(),
            sp.GetRequiredService<IEvidenceStore>(),
            sp.GetRequiredService<IFeedbackInbox>(),
            sp.GetRequiredService<IProjectSetups>(),
            sp.GetRequiredService<IAppRunSource>(),
            remember: inApp,
            leases: sp.GetService<IVolumeLeases>(),
            pace: new ReadPace(sp.GetRequiredService<IReadBudget>(), ReadPriority.Interactive))); // whoever asks waits for the answer
        services.AddSingleton<IEvidenceInputSource>(sp => new ToolInputs(sp.GetRequiredService<IProjectSetups>(), sp.GetRequiredService<IVolumeIdentityService>(), runs: sp.GetRequiredService<IAppRunSource>()));
    }
}
