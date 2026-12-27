using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.AgentApp.Repairs;

/// <summary>
/// Says once that an assistant proposed a repair. Quiet: no window, no question, and nothing runs from here. It has the
/// switches of the other assistant proposals (the Automatic page, <c>WINHANCE_PROPOSALS_WATCH=0</c>).
/// </summary>
public sealed class RepairWatchService(IRepairQueue queue, INoticeService? notices, IAutomaticFeatures? features, ILogService? log = null, TimeSpan? interval = null, Action? atStart = null) : BackgroundService
{
    /// <summary>Plans, proposals, journals and checkpoints older than this are removed.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromDays(180);

    /// <summary>The list of files of a copy that never began goes sooner: it can be many megabytes, and its plan held for a day.</summary>
    internal static readonly TimeSpan KeepUnused = TimeSpan.FromDays(7);

    private readonly HashSet<string> _told = new(StringComparer.Ordinal);
    private DateTime? _seen;

    /// <summary>Raised after a look found a proposal that was not there before (on a background thread).</summary>
    public event EventHandler? Arrived;

    /// <summary>One look at the queue; the notices posted. While nothing was added, the proposals of half a year are not read
    /// again every few seconds.</summary>
    internal IReadOnlyList<Notice> Look()
    {
        var posted = new List<Notice>();
        var settled = queue.SettledUtc;
        if (settled != null && settled == _seen)
        {
            return posted;
        }

        foreach (var proposal in queue.List().Where(p => p is { State: RepairProposalState.Waiting, Principal: not null }).Reverse())
        {
            if (_told.Add(proposal.Id))
            {
                var notice = new Notice(NoticeKind.AssistantProposal, "An assistant proposes a repair", $"\"{proposal.Title}\". Review it in File Manager > Projects > Repairs; nothing changes until you approve.", ChangeProposalWatchService.NoticeElapsed) { Items = 1 };
                notices?.Post(notice);
                posted.Add(notice);
            }
        }

        _seen = settled;
        if (posted.Count > 0)
        {
            Arrived?.Invoke(this, EventArgs.Empty);
        }

        return posted;
    }

    /// <summary>Removes the contract's own files that are older than <see cref="Keep"/>. The switches stay.</summary>
    internal static int Prune(string root, DateTime now)
    {
        var removed = 0;
        foreach (var (folder, pattern) in new[] { ("plans", "plan-*.json"), ("repairs", "*-*.json"), ("runs", "run-*.jsonl"), ("copies", "man-*") })
        {
            var at = Path.Combine(root, folder);
            foreach (var file in Directory.Exists(at) ? Directory.EnumerateFiles(at, pattern) : Array.Empty<string>())
            {
                var age = now - File.GetLastWriteTimeUtc(file);
                if (age > Keep || (age > KeepUnused && folder == "copies" && !File.Exists(Path.ChangeExtension(file, ".log"))))
                {
                    AgentFiles.Clear(file);
                    removed++;
                }
            }
        }

        // What a program that was ended in the middle of a write left.
        foreach (var left in Directory.Exists(root) ? Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories) : Array.Empty<string>())
        {
            if (now - File.GetLastWriteTimeUtc(left) > TimeSpan.FromDays(1))
            {
                AgentFiles.Clear(left);
                removed++;
            }
        }

        return removed;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!ChangeProposalWatchService.Enabled)
        {
            return;
        }

        try
        {
            for (var pruned = false; ;)
            {
                await Task.Delay(interval ?? TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
                try
                {
                    if (!pruned)
                    {
                        pruned = true;
                        atStart?.Invoke();
                        Prune(AgentFiles.Folder(string.Empty), DateTime.UtcNow);
                    }

                    if (features?.IsOn(AutomaticFeatureIds.AssistantProposals) != false && !AgentSwitch.IsOff("propose_repair"))
                    {
                        Look();
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Whatever it was: the next look may go well, and without this one there would be none until the next start.
                    log?.Log(LogLevel.Warning, $"Repairs: the queue could not be read: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
