using System;
using System.Collections.Generic;
using System.IO;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.DriveCare;

/// <summary>What the app's last drive health check noticed, by disk number, in a small file: the MCP server does not check
/// disks itself and says the same about them.</summary>
public sealed class SavedDiskVerdict(string? folder = null) : IDiskVerdict
{
    private readonly string _file = Path.Combine(folder ?? AgentFiles.Folder("drivecare"), "verdict.json");

    /// <inheritdoc/>
    public string? Concern(int diskNumber, DateTime attachedUtc) =>
        // An older answer is about whatever disk had this number then.
        AgentFiles.Read<Saved>(_file) is { Concerns: not null } saved && saved.CheckedUtc >= attachedUtc ? saved.Concerns.GetValueOrDefault(diskNumber) : null;

    public void Save(DateTime checkedUtc, IReadOnlyDictionary<int, string> concerns) => AgentFiles.Write(_file, new Saved(checkedUtc, concerns));

    private sealed record Saved(DateTime CheckedUtc, IReadOnlyDictionary<int, string> Concerns);
}
