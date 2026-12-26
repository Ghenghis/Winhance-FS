using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Winhance.Core.Features.Agent;

namespace Winhance.Mcp;

/// <summary>The agent contract's tools: every <see cref="IAgentTools"/> class of this program, less those turned off.</summary>
internal static class AgentToolCatalog
{
    private static readonly IReadOnlyList<(Type Type, MethodInfo Method, string Name)> All = typeof(AgentToolCatalog).Assembly.GetTypes()
        .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IAgentTools).IsAssignableFrom(t))
        .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance).Select(m => (Type: t, Method: m, Name: m.GetCustomAttribute<McpServerToolAttribute>()?.Name)))
        .Where(t => t.Name != null)
        .Select(t => (t.Type, t.Method, t.Name!))
        .OrderBy(t => t.Item3, StringComparer.Ordinal)
        .ToList();

    /// <summary>Gets the tools a client can call, with the version of their contract.</summary>
    public static IReadOnlyList<string> On => All.Where(t => !AgentSwitch.IsOff(t.Name)).Select(t => t.Name + "@1").ToList();

    /// <summary>Gets the tools this PC's user turned off.</summary>
    public static IReadOnlyList<string> Off => All.Where(t => AgentSwitch.IsOff(t.Name)).Select(t => t.Name).ToList();

    /// <summary>Gets the tools that put something before the user: nothing here changes a file itself.</summary>
    public static IReadOnlyList<string> Proposals => new[] { "propose_moves", "propose_renames", "propose_recycle" }.Concat(On.Select(t => t.Split('@')[0]).Where(t => t.StartsWith("propose_", StringComparison.Ordinal))).ToList();

    public static IMcpServerBuilder WithAgentTools(this IMcpServerBuilder builder)
    {
        foreach (var tool in All.Where(t => !AgentSwitch.IsOff(t.Name)))
        {
            builder.Services.AddSingleton(services => McpServerTool.Create(
                tool.Method,
                request => ActivatorUtilities.CreateInstance(request.Services ?? services, tool.Type),
                new McpServerToolCreateOptions { Services = services }));
        }

        return builder;
    }
}
