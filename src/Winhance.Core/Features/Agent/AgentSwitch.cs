using System;
using System.Linq;

namespace Winhance.Core.Features.Agent;

/// <summary>
/// Turns parts of the agent contract off without a new build: <c>WINHANCE_FS_AGENT_OFF</c> is <c>all</c>, or names of
/// tools and operations separated by commas (<c>usb_diagnose,repair_acl</c>).
/// </summary>
public static class AgentSwitch
{
    public static bool IsOff(string name) => IsOff(name, Environment.GetEnvironmentVariable("WINHANCE_FS_AGENT_OFF"));

    public static bool IsOff(string name, string? list) =>
        (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(n => n.Equals("all", StringComparison.OrdinalIgnoreCase) || n.Equals(name, StringComparison.OrdinalIgnoreCase));
}
