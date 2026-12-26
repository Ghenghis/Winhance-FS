using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.Board;

/// <summary>The board over all pinned projects (see <see cref="IAgentBoard"/>). It keeps what it read last, so another look
/// costs little more than the lists of the folders.</summary>
public sealed class AgentBoard(IVolumeIdentityService volumes, IHermesBridge hermes, IVolumeHealth? health = null, Func<DateTime>? clock = null) : IAgentBoard
{
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private readonly object _gate = new();
    private Dictionary<string, BoardProject> _last = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public BoardState Read(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var projects = new List<BoardProject>();
            foreach (var project in volumes.Current().Projects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                projects.Add(health?.Of(project.VolumeId) is { State: VolumeIoState.Stop } bad
                    ? new BoardProject(project.Id, project.Name) { Problem = "Its drive is left alone: " + bad.Reason }
                    : hermes.Look(project.Id, _last.GetValueOrDefault(project.Id), cancellationToken));
            }

            _last = projects.ToDictionary(p => p.ProjectId, StringComparer.Ordinal);
            var now = _clock();
            return new BoardState(now, projects, BoardRules.Find(projects, now));
        }
    }
}

public sealed class BoardModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp) =>
        services.AddSingleton<IAgentBoard>(sp => new AgentBoard(sp.GetRequiredService<IVolumeIdentityService>(), sp.GetRequiredService<IHermesBridge>(), sp.GetService<IVolumeHealth>()));
}
