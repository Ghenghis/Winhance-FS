using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.AgentApp.Assistants;

/// <summary>Connecting assistants to the MCP server (HP-06 to HP-08), in the app only.</summary>
public sealed class AssistantsModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        if (inApp)
        {
            services.TryAddSingleton<IServerProgram, SystemServerProgram>();
            services.TryAddSingleton<AssistantConnections>();
            services.TryAddSingleton<IAssistantConnections>(sp => sp.GetRequiredService<AssistantConnections>());
            services.AddSingleton<IRepairOperation, ConnectClientOperation>();
        }
    }
}
