using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.AgentApp.Board;

/// <summary>
/// Looks at the agent board now and then and says once what needs somebody: one quiet notice for each new finding that is
/// at least of medium severity. What was told is remembered across starts, so nothing is told twice. It changes nothing and
/// writes nothing into a project. Its switch is on the Automatic page; <c>WINHANCE_FS_AGENT_OFF=work_board</c> stops it too.
/// </summary>
public sealed class AgentWatchService(IAgentBoard board, INoticeService? notices, IAutomaticFeatures? features, IBackgroundWork? work = null, ILogService? log = null, string? folder = null, Func<DateTime>? clock = null, TimeSpan? interval = null) : BackgroundService
{
    /// <summary>A finding that was not there for so long is forgotten, and would be told again.</summary>
    internal static readonly TimeSpan Keep = TimeSpan.FromDays(90);

    private readonly string _file = Path.Combine(folder ?? AgentFiles.Folder("board"), "told.json");
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private Dictionary<string, DateTime>? _told;

    private TimeSpan Every => interval ?? TimeSpan.FromMinutes(1);

    /// <summary>One look at the board; the notices posted.</summary>
    internal IReadOnlyList<Notice> Look(CancellationToken cancellationToken = default)
    {
        var state = board.Read(cancellationToken);
        var now = _clock();
        _told ??= AgentFiles.Read<Dictionary<string, DateTime>>(_file) ?? new Dictionary<string, DateTime>();
        var found = state.Findings.Where(f => f.Severity >= BoardSeverity.Medium).ToList();
        var fresh = found.Where(f => !_told.ContainsKey(f.Id)).ToList();
        found.ForEach(f => _told[f.Id] = now);
        if (fresh.Count > 0)
        {
            // Remembered first: rather a notice less than the same one again after every start.
            Save(now);
        }

        // The notice bar keeps the last one, so the worst comes last.
        var posted = fresh.OrderBy(f => f.Severity).Select(f => new Notice(NoticeKind.AgentNeedsLook, Title(f), $"{f.ProjectName}: {f.What} See File Manager > Projects > Agents.", ChangeProposalWatchService.NoticeElapsed) { Items = 1 }).ToList();
        posted.ForEach(n => notices?.Post(n));
        features?.Report(AutomaticFeatureIds.AgentWatch, $"Projects with HermesProof: {state.Projects.Count(p => p.HasCoordinator)}; to look at: {found.Count}");
        return posted;
    }

    /// <summary>When to look again: with hundreds of projects a look takes longer, so it is made less often and the watch never
    /// takes more than a thousandth of the PC's time.</summary>
    internal TimeSpan Next(TimeSpan took) => took * 1000 > Every ? took * 1000 : Every;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (AgentSwitch.IsOff("work_board"))
        {
            return;
        }

        try
        {
            await (work?.AppShown ?? Task.CompletedTask).WaitAsync(stoppingToken).ConfigureAwait(false);
            for (var wait = Every; ;)
            {
                await Task.Delay(wait, stoppingToken).ConfigureAwait(false);
                if (work?.IsPaused == true || features?.IsOn(AutomaticFeatureIds.AgentWatch) == false)
                {
                    continue;
                }

                var started = Stopwatch.GetTimestamp();
                try
                {
                    Look(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Whatever another program's files hold: it must not end the app's other background work, and the next look may go well.
                    log?.Log(LogLevel.Warning, $"Agent watch: the board could not be read: {ex.Message}");
                }

                wait = Next(Stopwatch.GetElapsedTime(started));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Save(DateTime now)
    {
        foreach (var old in _told!.Where(t => now - t.Value > Keep).Select(t => t.Key).ToList())
        {
            _told!.Remove(old);
        }

        try
        {
            AgentFiles.Write(_file, _told);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Log(LogLevel.Warning, $"Agent watch: what was told could not be saved: {ex.Message}");
        }
    }

    private static string Title(BoardFinding finding) => finding.Kind switch
    {
        "silent_agent" => "A coding agent has gone silent",
        "lock_ran_out" => "The lock of a coding agent ran out",
        "claim_ran_out" => "The claim of a coding agent ran out",
        "no_answer" => "A coding agent waits for an answer",
        "ledger_broken" => "An evidence ledger is damaged",
        "separate_folders" => "Coding agents work in separate folders",
        _ => "A task of a coding agent is stuck",
    };
}

/// <summary>Only the app watches; the MCP server answers when it is asked.</summary>
public sealed class AgentWatchModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        if (inApp)
        {
            services.AddSingleton(sp => new AgentWatchService(sp.GetRequiredService<IAgentBoard>(), sp.GetService<INoticeService>(), sp.GetService<IAutomaticFeatures>(), sp.GetService<IBackgroundWork>(), sp.GetService<ILogService>()));
            services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<AgentWatchService>());
        }
    }
}
