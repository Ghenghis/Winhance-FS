using ModelContextProtocol.Server;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Mcp;

/// <summary>Who is asking. Every tool that saves something in a client's name takes the name from here, so that the plan
/// one tool saves is the client's own plan for the next.</summary>
internal static class Caller
{
    /// <summary>The client's name as the user is shown it; null when it gives none.</summary>
    public static string? NameOf(McpServer? server) => server?.ClientInfo is { } info ? ClientName.Of(info.Title, info.Name) : null;
}
