using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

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
            builder.Services.AddSingleton<McpServerTool>(services => new Answering(
                McpServerTool.Create(
                    tool.Method,
                    request => ActivatorUtilities.CreateInstance(request.Services ?? services, tool.Type),
                    new McpServerToolCreateOptions { Services = services }),
                services.GetRequiredService<IVolumeIdentityService>()));
        }

        return builder;
    }

    /// <summary>A tool that also answers in the contract's form when Winhance-FS's data folder cannot be read or written: full,
    /// read-only, or on a drive that is away. The client learns what is wrong instead of only that something is.</summary>
    private sealed class Answering(McpServerTool tool, IVolumeIdentityService volumes) : DelegatingMcpServerTool(tool)
    {
        public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
        {
            try
            {
                return await base.InvokeAsync(request, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var id = request.Params?.Arguments?.TryGetValue("requestId", out var given) == true && given.ValueKind == JsonValueKind.String ? given.GetString()! : string.Empty;
                var text = Reply.Fail(id, volumes.Current(), ex is IOException ? "io_error" : "access_denied", $"A file could not be read or written: {ex.Message}");
                return new CallToolResult { Content = [new TextContentBlock { Text = text }] };
            }
        }
    }
}
