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

    /// <summary>Gets what a client is told about these tools. A sentence that names one that is off is left out.</summary>
    public static string Instructions => string.Concat(new[]
    {
        "volume_list names every drive by identity, connected or not, and the projects the user pinned on them. ",
        "A drive letter can be another drive after a swap: call project_brief for a pinned project before working in its folder and use only the path it returns. ",
        "usb_diagnose explains why an external drive is slow. ",
        "The tools for developers below take a requestId you choose and return a small reply with status, warnings and data. Long " +
        "ones answer with a jobId: poll job_status, and job_unsubscribe when you no longer need it (others may). ",
        "Before running a build, test or scan again, ask evidence_lookup whether its last result still holds. ",
        "access_diagnose says why a file operation fails and who holds the file: use it before trying anything else. ",
        "project_inventory finds projects, their copies and work that exists only once. ",
        "path_audit finds what a moved project left behind. ",
        "storage_plan says what takes the space, what is protected and what may go. ",
        "toolchain_check says which tools and editors a project really gets. ",
        "gate_summary reads a game's test results, replays and pending feedback, and never counts silence as approval. ",
        "agent_handoff gives a redacted packet for another PC. ",
        "work_board shows what every coding agent does in all pinned projects, who has locked what and what is stuck: look there before you start; claim and lock in HermesProof itself. ",
        "propose_repair puts a plan one of them made (planId) before the user, who reviews every step, runs it and can undo it in the app; no tool approves or runs anything. ",
    }.Where(s => !Off.Any(s.Contains)).Append(AgentPrompts.On.Count > 0 ? "The prompts of this server are ready-made workflows that chain these tools for one purpose. " : string.Empty));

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
